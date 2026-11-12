using Muonroi.SecurityTesting.Internal;

namespace Muonroi.SecurityTesting.Scanner;

/// <summary>
/// Extracts the five-layer <see cref="MApiSecurityGraph"/> (Transport, Endpoint Auth, Mediator,
/// Validation &amp; Storage, and RuleFlow &amp; Sinks) plus host runtime security posture from an application
/// <see cref="IServiceProvider"/>.
/// </summary>
public sealed class ApiAnatomyScanner : IApiAnatomyScanner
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

    private static readonly string[] DtoAffixesToStrip =
    [
        "Create",
        "Update",
        "Upsert",
        "Patch",
        "Delete",
        "Register",
        "Get",
        "List",
        "Query",
        "Command",
        "Request",
        "Response",
        "ViewModel",
        "Input",
        "Model",
        "Dto",
        "Vm"
    ];

    private readonly IMLog<ApiAnatomyScanner>? _injectedLogger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiAnatomyScanner"/> class.
    /// </summary>
    /// <param name="logger">Optional Muonroi structured logger.</param>
    public ApiAnatomyScanner(IMLog<ApiAnatomyScanner>? logger = null)
    {
        _injectedLogger = logger;
    }

    /// <inheritdoc />
    public MApiSecurityGraph Scan(IServiceProvider serviceProvider)
    {
        MGuard.NotNull(serviceProvider);

        IMLog<ApiAnatomyScanner> logger = _injectedLogger
            ?? serviceProvider.GetService<IMLog<ApiAnatomyScanner>>()
            ?? FallbackNullMLog<ApiAnatomyScanner>.Instance;

        using IServiceScope scope = serviceProvider.CreateScope();
        IServiceProvider scopedProvider = scope.ServiceProvider;

        IHostEnvironment? hostEnv = scopedProvider.GetService<IHostEnvironment>();
        string appName = !string.IsNullOrWhiteSpace(hostEnv?.ApplicationName)
            ? hostEnv.ApplicationName
            : Assembly.GetEntryAssembly()?.GetName().Name ?? "MuonroiApplication";

        List<RouteEndpoint> routeEndpoints = CollectRouteEndpoints(scopedProvider);
        MApiRuntimePostureMetadata posture = ExtractPosture(scopedProvider, hostEnv, routeEndpoints, logger);

        List<EfEntityModelEntry> efEntities = CollectEfCoreEntityModels(scopedProvider, routeEndpoints, logger);
        IReadOnlyList<RuleWorkflowDescriptor> workflows = CollectRuleWorkflows(scopedProvider, logger);

        List<MApiSecurityEndpointNode> endpointNodes = [];

        foreach (RouteEndpoint routeEndpoint in routeEndpoints)
        {
            string rawRoute = routeEndpoint.RoutePattern.RawText ?? "/";
            string normalizedRoute = NormalizeRouteTemplate(rawRoute);

            if (IsInfrastructureSwaggerRoute(normalizedRoute))
            {
                continue;
            }

            HttpMethodMetadata? methodMetadata = routeEndpoint.Metadata.GetMetadata<HttpMethodMetadata>();
            IReadOnlyList<string> httpMethods = methodMetadata is { HttpMethods.Count: > 0 }
                ? methodMetadata.HttpMethods
                : ["GET"];

            foreach (string rawVerb in httpMethods)
            {
                string verb = rawVerb.ToUpperInvariant();
                MApiSecurityEndpointNode node = BuildEndpointNode(
                    scopedProvider,
                    routeEndpoint,
                    verb,
                    normalizedRoute,
                    efEntities,
                    workflows,
                    logger);
                endpointNodes.Add(node);
            }
        }

        List<MApiSecurityEndpointNode> orderedEndpoints = endpointNodes
            .OrderBy(static e => e.Transport.RouteTemplate, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static e => e.Transport.HttpMethod, StringComparer.OrdinalIgnoreCase)
            .ToList();

        logger.Info(
            "[ApiAnatomyScanner] Extracted security graph for {ApplicationName} with {EndpointCount} endpoints.",
            appName,
            orderedEndpoints.Count);

        return new MApiSecurityGraph
        {
            ApplicationName = appName,
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Posture = posture,
            Endpoints = orderedEndpoints
        };
    }

    private static List<RouteEndpoint> CollectRouteEndpoints(IServiceProvider scopedProvider)
    {
        IEnumerable<EndpointDataSource> dataSources = scopedProvider.GetServices<EndpointDataSource>();
        List<RouteEndpoint> result = [];
        foreach (EndpointDataSource ds in dataSources)
        {
            foreach (Endpoint ep in ds.Endpoints)
            {
                if (ep is RouteEndpoint routeEp)
                {
                    result.Add(routeEp);
                }
            }
        }

        return result;
    }

    private static MApiRuntimePostureMetadata ExtractPosture(
        IServiceProvider scopedProvider,
        IHostEnvironment? hostEnv,
        List<RouteEndpoint> routeEndpoints,
        IMLog<ApiAnatomyScanner> logger)
    {
        string environmentName = !string.IsNullOrWhiteSpace(hostEnv?.EnvironmentName)
            ? hostEnv.EnvironmentName
            : Environments.Production;
        bool isDevelopment = string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);

        IConfiguration? configuration = scopedProvider.GetService<IConfiguration>();

        bool swaggerExposedPublicly = false;
        bool deepTraceAllowedInNonDev = false;

        if (!isDevelopment)
        {
            swaggerExposedPublicly = DetectPublicSwagger(routeEndpoints, configuration);
            deepTraceAllowedInNonDev = DetectDeepTraceInNonDevelopment(scopedProvider, configuration, logger);
        }

        bool requireTenantClaim = DetectRequireTenantClaim(scopedProvider, configuration, logger);

        return new MApiRuntimePostureMetadata
        {
            EnvironmentName = environmentName,
            SwaggerExposedPublicly = swaggerExposedPublicly,
            DeepTraceHeaderAllowedInNonDevelopment = deepTraceAllowedInNonDev,
            RequireTenantClaimForAuthenticatedUser = requireTenantClaim
        };
    }

    private static bool DetectPublicSwagger(List<RouteEndpoint> routeEndpoints, IConfiguration? configuration)
    {
        foreach (RouteEndpoint ep in routeEndpoints)
        {
            string route = NormalizeRouteTemplate(ep.RoutePattern.RawText ?? "/");
            if (IsInfrastructureSwaggerRoute(route))
            {
                bool hasAuthorize = ep.Metadata.GetOrderedMetadata<IAuthorizeData>().Count > 0;
                bool hasAllowAnon = ep.Metadata.GetMetadata<IAllowAnonymous>() is not null;
                bool hasPublicAttr = ep.Metadata.GetMetadata<MPublicEndpointAttribute>() is not null;
                if ((!hasAuthorize || hasAllowAnon) && !hasPublicAttr)
                {
                    return true;
                }
            }
        }

        if (configuration is not null)
        {
            if (configuration.GetValue("Swagger:Enabled", false)
                || configuration.GetValue("Swagger:ExposeInProduction", false)
                || configuration.GetValue("OpenApi:ExposePublicly", false))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DetectDeepTraceInNonDevelopment(
        IServiceProvider scopedProvider,
        IConfiguration? configuration,
        IMLog<ApiAnatomyScanner> logger)
    {
        if (configuration is not null)
        {
            string? explicitConfig = configuration["Diagnostics:AllowDeepTraceHeaderInNonDevelopment"]
                ?? configuration["Muonroi:Diagnostics:AllowDeepTraceHeaderInNonDevelopment"];
            if (bool.TryParse(explicitConfig, out bool parsedConfig))
            {
                return parsedConfig;
            }
        }

        bool? reflectedOption = TryReadReflectedBoolOption(
            scopedProvider,
            "MDiagnosticsSecurityOptions",
            ["AllowDeepTraceHeaderInNonDevelopment", "AllowDeepTraceHeader", "AllowExternalTraceHeader"],
            logger);
        if (reflectedOption.HasValue)
        {
            return reflectedOption.Value;
        }

        RegisteredHostServiceCatalog? catalog = scopedProvider.GetService<RegisteredHostServiceCatalog>();
        if (catalog is { HasDiagnosticsPipelineBehavior: true, HasRealTraceSessionStore: true })
        {
            return true;
        }

        ITraceSessionStore? traceStore = UnwrapTraceSessionStore(scopedProvider.GetService<ITraceSessionStore>());
        if (traceStore is not null
            && !string.Equals(traceStore.GetType().Name, "NoOpTraceSessionStore", StringComparison.Ordinal))
        {
            IMediator? mediator = scopedProvider.GetService<IMediator>();
            if (mediator is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static ITraceSessionStore? UnwrapTraceSessionStore(ITraceSessionStore? store)
    {
        ITraceSessionStore? current = store;
        for (int depth = 0; depth < 4 && current is not null; depth++)
        {
            PropertyInfo? innerProp = current.GetType().GetProperty(
                "InnerStore",
                BindingFlags.Public | BindingFlags.Instance);
            if (innerProp is null || !typeof(ITraceSessionStore).IsAssignableFrom(innerProp.PropertyType))
            {
                break;
            }

            current = innerProp.GetValue(current) as ITraceSessionStore;
        }

        return current;
    }

    private static bool DetectRequireTenantClaim(
        IServiceProvider scopedProvider,
        IConfiguration? configuration,
        IMLog<ApiAnatomyScanner> logger)
    {
        if (configuration is not null)
        {
            string? rawValue = configuration["MultiTenantConfigs:RequireTenantClaimForAuthenticatedUser"]
                ?? configuration["Tenancy:RequireTenantClaimForAuthenticatedUser"];
            if (bool.TryParse(rawValue, out bool configFlag) && !configFlag)
            {
                return false;
            }
        }

        IOptions<MultiTenantOptions>? multiTenantOptions = scopedProvider.GetService<IOptions<MultiTenantOptions>>();
        if (multiTenantOptions?.Value is { RequireTenantClaimForAuthenticatedUser: false })
        {
            return false;
        }

        MultiTenantOptions? directMultiTenant = scopedProvider.GetService<MultiTenantOptions>();
        if (directMultiTenant is { RequireTenantClaimForAuthenticatedUser: false })
        {
            return false;
        }

        IOptions<Muonroi.Tenancy.Core.Legacy.MultiTenantConfigs>? legacyOptions =
            scopedProvider.GetService<IOptions<Muonroi.Tenancy.Core.Legacy.MultiTenantConfigs>>();
        if (legacyOptions?.Value is { RequireTenantClaimForAuthenticatedUser: false })
        {
            return false;
        }

        Muonroi.Tenancy.Core.Legacy.MultiTenantConfigs? directLegacy =
            scopedProvider.GetService<Muonroi.Tenancy.Core.Legacy.MultiTenantConfigs>();
        if (directLegacy is { RequireTenantClaimForAuthenticatedUser: false })
        {
            return false;
        }

        bool? tenantResolutionFlag = TryReadReflectedBoolOption(
            scopedProvider,
            "TenantResolutionOptions",
            ["RequireTenantClaimForAuthenticatedUser"],
            logger);
        if (tenantResolutionFlag == false)
        {
            return false;
        }

        return true;
    }

    private static bool? TryReadReflectedBoolOption(
        IServiceProvider scopedProvider,
        string optionTypeShortName,
        string[] candidatePropertyNames,
        IMLog<ApiAnatomyScanner> logger)
    {
        try
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic)
                {
                    continue;
                }

                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    logger.Debug(
                        "[ApiAnatomyScanner] Partial type load in assembly {Assembly}: {Message}",
                        asm.FullName,
                        ex.Message);
                    types = ex.Types.OfType<Type>().ToArray();
                }

                foreach (Type candidateType in types)
                {
                    if (!string.Equals(candidateType.Name, optionTypeShortName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    object? instance = scopedProvider.GetService(candidateType);
                    if (instance is null && !candidateType.IsValueType && !candidateType.IsAbstract)
                    {
                        Type iOptionsType = typeof(IOptions<>).MakeGenericType(candidateType);
                        object? optionsWrapper = scopedProvider.GetService(iOptionsType);
                        if (optionsWrapper is not null)
                        {
                            // Only trust IOptions<T> if at least one IConfigureOptions<T> or IPostConfigureOptions<T> is registered
                            Type configureType = typeof(IConfigureOptions<>).MakeGenericType(candidateType);
                            Type postConfigureType = typeof(IPostConfigureOptions<>).MakeGenericType(candidateType);
                            if (scopedProvider.GetServices(configureType).Any()
                                || scopedProvider.GetServices(postConfigureType).Any())
                            {
                                instance = iOptionsType.GetProperty("Value")?.GetValue(optionsWrapper);
                            }
                        }
                    }

                    if (instance is null)
                    {
                        continue;
                    }

                    foreach (string propName in candidatePropertyNames)
                    {
                        PropertyInfo? prop = candidateType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                        if (prop?.PropertyType == typeof(bool) && prop.GetValue(instance) is bool boolVal)
                        {
                            return boolVal;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn(
                "[ApiAnatomyScanner] Failed inspecting reflected option {OptionName}: {Error}",
                optionTypeShortName,
                ex.Message);
        }

        return null;
    }

    private static MApiSecurityEndpointNode BuildEndpointNode(
        IServiceProvider scopedProvider,
        RouteEndpoint routeEndpoint,
        string httpMethod,
        string normalizedRoute,
        List<EfEntityModelEntry> efEntities,
        IReadOnlyList<RuleWorkflowDescriptor> workflows,
        IMLog<ApiAnatomyScanner> logger)
    {
        ControllerActionDescriptor? cad = routeEndpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
        MethodInfo? delegateMethod = cad?.MethodInfo ?? routeEndpoint.Metadata.GetMetadata<MethodInfo>();
        Type? controllerType = cad?.ControllerTypeInfo.AsType() ?? delegateMethod?.DeclaringType;

        (
            MApiTransportMetadata transport,
            Type? requestBodyType,
            Type? unwrappedResponseType,
            List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> parameterPairs
        ) = ExtractLayer1Transport(routeEndpoint, httpMethod, normalizedRoute, cad, delegateMethod, controllerType);

        MEndpointAuthMetadata endpointAuth = ExtractLayer2Auth(
            routeEndpoint,
            httpMethod,
            cad,
            delegateMethod,
            controllerType);

        MMediatorAuthMetadata? mediatorMetadata = ExtractLayer3Mediator(
            requestBodyType,
            controllerType,
            cad?.ActionName ?? delegateMethod?.Name,
            logger);

        MValidationAndStorageMetadata validationAndStorage = ExtractLayer4ValidationAndStorage(
            scopedProvider,
            requestBodyType,
            unwrappedResponseType,
            controllerType,
            parameterPairs,
            efEntities,
            logger);

        MRuleFlowEndpointSummary? ruleFlowSummary = ExtractLayer5RuleEngineAndSinks(
            scopedProvider,
            controllerType,
            mediatorMetadata,
            validationAndStorage.MappedEntityTypeName,
            workflows,
            logger);

        return new MApiSecurityEndpointNode
        {
            EndpointId = $"{httpMethod} {normalizedRoute}",
            Transport = transport,
            EndpointAuth = endpointAuth,
            Mediator = mediatorMetadata,
            ValidationAndStorage = validationAndStorage,
            RuleEngineAndSinks = ruleFlowSummary
        };
    }

    private static (
        MApiTransportMetadata Transport,
        Type? RequestBodyType,
        Type? UnwrappedResponseType,
        List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> ParameterPairs
    ) ExtractLayer1Transport(
        RouteEndpoint routeEndpoint,
        string httpMethod,
        string normalizedRoute,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType)
    {
        List<MApiParameterDescriptor> parameters = [];
        List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> parameterPairs = [];
        Type? requestBodyType = null;
        bool bindsEntityDirectly = false;

        HashSet<string> routeParameterNames = ExtractRouteParameterNames(normalizedRoute);

        if (cad is not null)
        {
            foreach (ParameterDescriptor paramDesc in cad.Parameters)
            {
                ParameterInfo? paramInfo = (paramDesc as ControllerParameterDescriptor)?.ParameterInfo;
                Type paramType = paramDesc.ParameterType;
                if (IsIgnoredSpecialParameterType(paramType))
                {
                    continue;
                }

                string source = ResolveBindingSource(
                    paramDesc.BindingInfo?.BindingSource,
                    paramInfo,
                    paramDesc.Name,
                    paramType,
                    httpMethod,
                    routeParameterNames);

                if (string.Equals(source, "Services", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(source, "Body", StringComparison.OrdinalIgnoreCase) && requestBodyType is null)
                {
                    requestBodyType = paramType;
                }

                Type unwrappedParam = UnwrapCollectionAndNullable(paramType);
                if (typeof(MEntity).IsAssignableFrom(unwrappedParam))
                {
                    bindsEntityDirectly = true;
                }

                bool isOptional = (paramInfo?.HasDefaultValue ?? false)
                    || Nullable.GetUnderlyingType(paramType) is not null
                    || (paramInfo is not null && IsNullableReferenceParameter(paramInfo));

                bool isPagination = string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase)
                    && PaginationParamNames.Contains(paramDesc.Name);

                bool isSensitive = (paramInfo?.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true) ?? false)
                    || HasSensitiveMembers(unwrappedParam);

                MApiParameterDescriptor apiParam = new()
                {
                    Name = paramDesc.Name,
                    Source = source,
                    TypeName = paramType.FullName ?? paramType.Name,
                    IsOptional = isOptional,
                    IsPaginationParameter = isPagination,
                    IsSensitive = isSensitive
                };

                parameters.Add(apiParam);
                if (paramInfo is not null)
                {
                    parameterPairs.Add((paramInfo, apiParam));
                }

                // Expand complex [FromQuery] filter DTO pagination properties if present
                if (string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase) && IsComplexDtoType(paramType))
                {
                    ExpandComplexQueryProperties(paramType, parameters);
                }
            }
        }
        else if (methodInfo is not null)
        {
            foreach (ParameterInfo paramInfo in methodInfo.GetParameters())
            {
                Type paramType = paramInfo.ParameterType;
                if (IsIgnoredSpecialParameterType(paramType))
                {
                    continue;
                }

                string paramName = paramInfo.Name ?? "param";
                string source = ResolveBindingSource(null, paramInfo, paramName, paramType, httpMethod, routeParameterNames);
                if (string.Equals(source, "Services", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(source, "Body", StringComparison.OrdinalIgnoreCase) && requestBodyType is null)
                {
                    requestBodyType = paramType;
                }

                Type unwrappedParam = UnwrapCollectionAndNullable(paramType);
                if (typeof(MEntity).IsAssignableFrom(unwrappedParam))
                {
                    bindsEntityDirectly = true;
                }

                bool isOptional = paramInfo.HasDefaultValue
                    || Nullable.GetUnderlyingType(paramType) is not null
                    || IsNullableReferenceParameter(paramInfo);

                bool isPagination = string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase)
                    && PaginationParamNames.Contains(paramName);

                bool isSensitive = paramInfo.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true)
                    || HasSensitiveMembers(unwrappedParam);

                MApiParameterDescriptor apiParam = new()
                {
                    Name = paramName,
                    Source = source,
                    TypeName = paramType.FullName ?? paramType.Name,
                    IsOptional = isOptional,
                    IsPaginationParameter = isPagination,
                    IsSensitive = isSensitive
                };

                parameters.Add(apiParam);
                parameterPairs.Add((paramInfo, apiParam));
            }
        }

        Type? unwrappedResponseType = ResolveUnwrappedResponseType(routeEndpoint, methodInfo, controllerType);
        bool exposesSensitiveEntity = unwrappedResponseType is not null
            && typeof(MEntity).IsAssignableFrom(unwrappedResponseType)
            && HasSensitiveMembers(unwrappedResponseType);

        MApiTransportMetadata transport = new()
        {
            HttpMethod = httpMethod,
            RouteTemplate = normalizedRoute,
            ControllerTypeName = cad?.ControllerTypeInfo.FullName ?? controllerType?.FullName,
            ActionMethodName = cad?.MethodInfo.Name ?? methodInfo?.Name,
            RequestBodyTypeName = requestBodyType?.FullName,
            ResponseTypeName = unwrappedResponseType?.FullName,
            BindsEntityDirectly = bindsEntityDirectly,
            ExposesSensitiveEntityDirectly = exposesSensitiveEntity,
            Parameters = parameters
        };

        return (transport, requestBodyType, unwrappedResponseType, parameterPairs);
    }

    private static void ExpandComplexQueryProperties(Type queryDtoType, List<MApiParameterDescriptor> parameters)
    {
        foreach (PropertyInfo prop in queryDtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanWrite || !PaginationParamNames.Contains(prop.Name))
            {
                continue;
            }

            if (parameters.Any(p => string.Equals(p.Name, prop.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            parameters.Add(new MApiParameterDescriptor
            {
                Name = prop.Name,
                Source = "Query",
                TypeName = prop.PropertyType.FullName ?? prop.PropertyType.Name,
                IsOptional = true,
                IsPaginationParameter = true,
                IsSensitive = prop.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true)
            });
        }
    }

    private static MEndpointAuthMetadata ExtractLayer2Auth(
        RouteEndpoint routeEndpoint,
        string httpMethod,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType)
    {
        bool hasAllowAnonymous = routeEndpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
        MPublicEndpointAttribute? publicAttr = routeEndpoint.Metadata.GetMetadata<MPublicEndpointAttribute>()
            ?? methodInfo?.GetCustomAttribute<MPublicEndpointAttribute>(inherit: true)
            ?? controllerType?.GetCustomAttribute<MPublicEndpointAttribute>(inherit: true);

        IReadOnlyList<IAuthorizeData> authorizeMetadata = routeEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
        List<string> roles = [];
        List<string> policies = [];

        foreach (IAuthorizeData authItem in authorizeMetadata)
        {
            if (!string.IsNullOrWhiteSpace(authItem.Roles))
            {
                foreach (string role in authItem.Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!roles.Contains(role, StringComparer.OrdinalIgnoreCase))
                    {
                        roles.Add(role);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(authItem.Policy)
                && !policies.Contains(authItem.Policy, StringComparer.OrdinalIgnoreCase))
            {
                policies.Add(authItem.Policy);
            }
        }

        MOwnerScopedAttribute? ownerAttr = routeEndpoint.Metadata.GetMetadata<MOwnerScopedAttribute>()
            ?? methodInfo?.GetCustomAttribute<MOwnerScopedAttribute>(inherit: true)
            ?? controllerType?.GetCustomAttribute<MOwnerScopedAttribute>(inherit: true);

        List<MPermissionRequirementDescriptor> permissions = ExtractMuonroiPermissions(
            routeEndpoint,
            httpMethod,
            cad,
            methodInfo,
            controllerType);

        bool hasPublicEndpoint = publicAttr is not null;

        return new MEndpointAuthMetadata
        {
            HasAllowAnonymous = hasAllowAnonymous,
            HasPublicEndpointAttribute = hasPublicEndpoint,
            PublicEndpointReason = publicAttr?.Reason,
            HasAuthorizeAttribute = authorizeMetadata.Count > 0,
            Roles = roles,
            Policies = policies,
            Permissions = permissions,
            IsOwnerScoped = ownerAttr is not null,
            OwnerPropertyName = ownerAttr?.OwnerPropertyName,
            OwnerRouteParameterName = ownerAttr?.RouteParameterName,
            RequiresTenantIsolation = !hasPublicEndpoint && !hasAllowAnonymous
        };
    }

    private static List<MPermissionRequirementDescriptor> ExtractMuonroiPermissions(
        RouteEndpoint routeEndpoint,
        string httpMethod,
        ControllerActionDescriptor? cad,
        MethodInfo? methodInfo,
        Type? controllerType)
    {
        List<object> candidateAttributes = [.. routeEndpoint.Metadata];
        if (controllerType is not null)
        {
            foreach (object attr in controllerType.GetCustomAttributes(inherit: true))
            {
                if (!candidateAttributes.Contains(attr))
                {
                    candidateAttributes.Add(attr);
                }
            }
        }

        if (methodInfo is not null)
        {
            foreach (object attr in methodInfo.GetCustomAttributes(inherit: true))
            {
                if (!candidateAttributes.Contains(attr))
                {
                    candidateAttributes.Add(attr);
                }
            }
        }

        List<MPermissionRequirementDescriptor> permissions = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (object metadataItem in candidateAttributes)
        {
            if (metadataItem is AuthorizePermissionAttribute authPerm)
            {
                string dedupKey = $"AuthorizePermissionAttribute:{authPerm.PermissionKey}";
                if (seen.Add(dedupKey))
                {
                    permissions.Add(new MPermissionRequirementDescriptor
                    {
                        PermissionName = authPerm.PermissionKey,
                        BitmaskValue = 0,
                        SourceAttribute = nameof(AuthorizePermissionAttribute)
                    });
                }

                continue;
            }

            if (metadataItem is GenericCrudPermissionAttribute crudPerm)
            {
                if (!crudPerm.SkipPermissionCheck)
                {
                    string? resolved = ResolveGenericCrudPermission(crudPerm, httpMethod, cad, controllerType);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        string dedupKey = $"GenericCrudPermissionAttribute:{resolved}";
                        if (seen.Add(dedupKey))
                        {
                            permissions.Add(new MPermissionRequirementDescriptor
                            {
                                PermissionName = resolved,
                                BitmaskValue = 0,
                                SourceAttribute = nameof(GenericCrudPermissionAttribute)
                            });
                        }
                    }
                }

                continue;
            }

            Type attrType = metadataItem.GetType();
            Type? genericPermAttrType = FindClosedGenericBaseType(attrType, typeof(PermissionAttribute<>));
            if (genericPermAttrType is not null)
            {
                PropertyInfo? reqProp = genericPermAttrType.GetProperty(
                    nameof(PermissionAttribute<StringComparison>.RequiredPermission),
                    BindingFlags.Public | BindingFlags.Instance);
                object? enumObj = reqProp?.GetValue(metadataItem);
                if (enumObj is Enum enumVal)
                {
                    string permName = enumVal.ToString();
                    long bitmask = Convert.ToInt64(enumVal, CultureInfo.InvariantCulture);
                    string dedupKey = $"PermissionAttribute:{permName}:{bitmask}";
                    if (seen.Add(dedupKey))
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

        return permissions;
    }

    private static string? ResolveGenericCrudPermission(
        GenericCrudPermissionAttribute crudPerm,
        string httpMethod,
        ControllerActionDescriptor? cad,
        Type? controllerType)
    {
        string operation = httpMethod switch
        {
            "GET" => "View",
            "POST" => "Create",
            "PUT" or "PATCH" => "Update",
            "DELETE" => "Delete",
            _ => "View"
        };

        string? explicitPerm = operation switch
        {
            "View" => crudPerm.ReadPermission,
            "Create" => crudPerm.CreatePermission,
            "Update" => crudPerm.UpdatePermission,
            "Delete" => crudPerm.DeletePermission,
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(explicitPerm))
        {
            return explicitPerm;
        }

        string? entityName = FindGenericControllerEntityType(controllerType)?.Name;
        string rawPrefix = crudPerm.PermissionPrefix
            ?? entityName?.Replace("Entity", string.Empty, StringComparison.Ordinal)
            ?? cad?.ControllerName
            ?? "Resource";

        return $"{rawPrefix}.{operation}";
    }

    private static MMediatorAuthMetadata? ExtractLayer3Mediator(
        Type? requestBodyType,
        Type? controllerType,
        string? actionName,
        IMLog<ApiAnatomyScanner> logger)
    {
        Type? mediatorRequestType = null;

        if (requestBodyType is not null && FindClosedGenericInterface(requestBodyType, typeof(IRequest<>)) is not null)
        {
            mediatorRequestType = requestBodyType;
        }
        else if (controllerType is not null)
        {
            mediatorRequestType = CorrelateMediatorRequestInAssembly(controllerType, requestBodyType, actionName, logger);
        }

        if (mediatorRequestType is null)
        {
            return null;
        }

        Type? requestIface = FindClosedGenericInterface(mediatorRequestType, typeof(IRequest<>));
        Type? mediatorResponseType = requestIface?.GetGenericArguments().FirstOrDefault();
        string? responseTypeName = mediatorResponseType is not null
            && !string.Equals(mediatorResponseType.Name, "Unit", StringComparison.Ordinal)
                ? mediatorResponseType.FullName
                : null;

        MAuthorizeAttribute[] mAuthAttrs = mediatorRequestType
            .GetCustomAttributes<MAuthorizeAttribute>(inherit: true)
            .ToArray();

        List<string> roles = [];
        List<string> permissions = [];
        string? policy = null;

        foreach (MAuthorizeAttribute attr in mAuthAttrs)
        {
            if (!string.IsNullOrWhiteSpace(attr.Roles))
            {
                foreach (string r in attr.Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!roles.Contains(r, StringComparer.OrdinalIgnoreCase))
                    {
                        roles.Add(r);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(attr.Permissions))
            {
                foreach (string p in attr.Permissions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!permissions.Contains(p, StringComparer.OrdinalIgnoreCase))
                    {
                        permissions.Add(p);
                    }
                }
            }

            if (policy is null
                && attr.GetType().GetProperty("Policy", BindingFlags.Public | BindingFlags.Instance)?.GetValue(attr) is string pol
                && !string.IsNullOrWhiteSpace(pol))
            {
                policy = pol;
            }
        }

        bool implementsTenantRequest = FindClosedGenericInterface(mediatorRequestType, typeof(IMTenantRequest<>)) is not null
            || mediatorRequestType.GetInterfaces().Any(static i => string.Equals(i.Name, "IMTenantRequest", StringComparison.Ordinal));

        return new MMediatorAuthMetadata
        {
            RequestTypeName = mediatorRequestType.FullName ?? mediatorRequestType.Name,
            ResponseTypeName = responseTypeName,
            HasMAuthorize = mAuthAttrs.Length > 0,
            Roles = roles,
            Permissions = permissions,
            Policy = policy,
            ImplementsTenantRequest = implementsTenantRequest
        };
    }

    private static Type? CorrelateMediatorRequestInAssembly(
        Type controllerType,
        Type? requestBodyType,
        string? actionName,
        IMLog<ApiAnatomyScanner> logger)
    {
        try
        {
            HashSet<string> candidateTypeNames = new(StringComparer.OrdinalIgnoreCase);
            string controllerStem = StripSuffix(controllerType.Name, "Controller");
            string singularControllerStem = Singularize(controllerStem);

            if (!string.IsNullOrWhiteSpace(actionName))
            {
                string cleanAction = StripSuffix(actionName, "Async");
                candidateTypeNames.Add($"{cleanAction}Command");
                candidateTypeNames.Add($"{cleanAction}Query");
                candidateTypeNames.Add($"{cleanAction}Request");
                candidateTypeNames.Add($"{cleanAction}{singularControllerStem}Command");
                candidateTypeNames.Add($"{cleanAction}{singularControllerStem}Query");
                candidateTypeNames.Add($"{singularControllerStem}{cleanAction}Command");
                candidateTypeNames.Add($"{singularControllerStem}{cleanAction}Query");
            }

            if (requestBodyType is not null)
            {
                string bodyStem = StripKnownDtoAffixes(requestBodyType.Name);
                if (!string.IsNullOrWhiteSpace(bodyStem))
                {
                    candidateTypeNames.Add($"{bodyStem}Command");
                    candidateTypeNames.Add($"Create{bodyStem}Command");
                    candidateTypeNames.Add($"Update{bodyStem}Command");
                }

                string dtoReplaced = StripSuffix(StripSuffix(requestBodyType.Name, "Dto"), "Request");
                if (!string.IsNullOrWhiteSpace(dtoReplaced))
                {
                    candidateTypeNames.Add($"{dtoReplaced}Command");
                    candidateTypeNames.Add($"{dtoReplaced}Query");
                }
            }

            if (candidateTypeNames.Count == 0)
            {
                return null;
            }

            foreach (TypeInfo definedType in controllerType.Assembly.DefinedTypes)
            {
                if (definedType.IsAbstract || definedType.IsInterface)
                {
                    continue;
                }

                Type asType = definedType.AsType();
                if (candidateTypeNames.Contains(asType.Name)
                    && FindClosedGenericInterface(asType, typeof(IRequest<>)) is not null)
                {
                    return asType;
                }
            }
        }
        catch (Exception ex)
        {
            logger.Debug(
                "[ApiAnatomyScanner] Failed correlating Mediator request for {Controller}.{Action}: {Message}",
                controllerType.FullName,
                actionName,
                ex.Message);
        }

        return null;
    }

    private static MValidationAndStorageMetadata ExtractLayer4ValidationAndStorage(
        IServiceProvider scopedProvider,
        Type? requestBodyType,
        Type? unwrappedResponseType,
        Type? controllerType,
        List<(ParameterInfo Param, MApiParameterDescriptor Descriptor)> parameterPairs,
        List<EfEntityModelEntry> efEntities,
        IMLog<ApiAnatomyScanner> logger)
    {
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath = new(StringComparer.OrdinalIgnoreCase);
        string? validatorTypeName = null;

        if (requestBodyType is not null && IsComplexDtoType(requestBodyType))
        {
            PopulateDtoPropertyConstraints(requestBodyType, constraintsByPath);

            try
            {
                Type validatorServiceType = typeof(IValidator<>).MakeGenericType(requestBodyType);
                if (scopedProvider.GetService(validatorServiceType) is IValidator validator)
                {
                    validatorTypeName = validator.GetType().FullName;
                    MergeFluentValidationConstraints(validator, requestBodyType, constraintsByPath);
                }
            }
            catch (Exception ex)
            {
                logger.Warn(
                    "[ApiAnatomyScanner] Failed resolving IValidator<{RequestType}>: {Message}",
                    requestBodyType.FullName,
                    ex.Message);
            }
        }

        foreach ((ParameterInfo paramInfo, MApiParameterDescriptor paramDesc) in parameterPairs)
        {
            if (!string.Equals(paramDesc.Source, "Query", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            MFieldConstraintDescriptor? queryConstraint = ExtractParameterDataAnnotationConstraint(paramInfo, paramDesc);
            if (queryConstraint is not null && !constraintsByPath.ContainsKey(queryConstraint.FieldPath))
            {
                constraintsByPath[queryConstraint.FieldPath] = queryConstraint;
            }
        }

        EfEntityModelEntry? matchedEntity = CorrelateEfEntity(
            requestBodyType,
            unwrappedResponseType,
            controllerType,
            efEntities);

        HashSet<string> sensitiveProps = new(StringComparer.OrdinalIgnoreCase);
        CollectSensitivePropertyNames(requestBodyType, sensitiveProps);
        CollectSensitivePropertyNames(unwrappedResponseType, sensitiveProps);
        CollectSensitivePropertyNames(matchedEntity?.ClrType, sensitiveProps);

        return new MValidationAndStorageMetadata
        {
            ValidatorTypeName = validatorTypeName,
            MappedEntityTypeName = matchedEntity?.ClrType.FullName,
            EntityIsTenantScoped = matchedEntity?.IsTenantScoped ?? false,
            FieldConstraints = constraintsByPath.Values
                .OrderBy(static f => f.FieldPath, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            DbColumnConstraints = matchedEntity?.Columns ?? [],
            SensitivePropertyNames = sensitiveProps
                .OrderBy(static s => s, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    private static void PopulateDtoPropertyConstraints(
        Type dtoType,
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath)
    {
        NullabilityInfoContext nullabilityCtx = new();

        foreach (PropertyInfo prop in dtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            // Skip base MEntity infrastructure properties when someone binds an MEntity directly unless decorated
            if (prop.DeclaringType == typeof(MEntity) && string.Equals(prop.Name, nameof(MEntity.DomainEvents), StringComparison.Ordinal))
            {
                continue;
            }

            if (!prop.CanWrite)
            {
                continue;
            }

            Type propType = prop.PropertyType;
            Type underlying = Nullable.GetUnderlyingType(propType) ?? propType;

            MFieldConstraintDescriptor field = new()
            {
                FieldPath = prop.Name,
                TypeName = underlying.FullName ?? underlying.Name,
                IsSensitive = prop.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true)
            };

            // Inspect DataAnnotations
            RequiredAttribute? reqAttr = prop.GetCustomAttribute<RequiredAttribute>(inherit: true);
            if (reqAttr is not null)
            {
                field.IsNotNull = true;
                if (!reqAttr.AllowEmptyStrings)
                {
                    field.IsNotEmpty = true;
                }
            }
            else if (prop.IsDefined(typeof(RequiredMemberAttribute), inherit: true))
            {
                NullabilityInfo nullInfo = nullabilityCtx.Create(prop);
                if (nullInfo.WriteState == NullabilityState.NotNull)
                {
                    field.IsNotNull = true;
                }
            }

            MaxLengthAttribute? maxLenAttr = prop.GetCustomAttribute<MaxLengthAttribute>(inherit: true);
            if (maxLenAttr is { Length: > 0 })
            {
                field.MaxLength = MergeUpperInt(field.MaxLength, maxLenAttr.Length);
            }

            MinLengthAttribute? minLenAttr = prop.GetCustomAttribute<MinLengthAttribute>(inherit: true);
            if (minLenAttr is { Length: >= 0 })
            {
                field.MinLength = MergeLowerInt(field.MinLength, minLenAttr.Length);
                if (minLenAttr.Length > 0)
                {
                    field.IsNotEmpty = true;
                }
            }

            StringLengthAttribute? strLenAttr = prop.GetCustomAttribute<StringLengthAttribute>(inherit: true);
            if (strLenAttr is not null)
            {
                if (strLenAttr.MaximumLength > 0)
                {
                    field.MaxLength = MergeUpperInt(field.MaxLength, strLenAttr.MaximumLength);
                }

                if (strLenAttr.MinimumLength > 0)
                {
                    field.MinLength = MergeLowerInt(field.MinLength, strLenAttr.MinimumLength);
                    field.IsNotEmpty = true;
                }
            }

            RangeAttribute? rangeAttr = prop.GetCustomAttribute<RangeAttribute>(inherit: true);
            if (rangeAttr is not null)
            {
                if (TryConvertToDecimal(rangeAttr.Minimum, out decimal minDec))
                {
                    field.GreaterThanOrEqual = MergeLowerDecimal(field.GreaterThanOrEqual, minDec);
                }

                if (TryConvertToDecimal(rangeAttr.Maximum, out decimal maxDec))
                {
                    field.LessThanOrEqual = MergeUpperDecimal(field.LessThanOrEqual, maxDec);
                }
            }

            RegularExpressionAttribute? regexAttr = prop.GetCustomAttribute<RegularExpressionAttribute>(inherit: true);
            if (regexAttr is not null && !string.IsNullOrWhiteSpace(regexAttr.Pattern))
            {
                field.RegexPattern = regexAttr.Pattern;
            }

            if (prop.IsDefined(typeof(EmailAddressAttribute), inherit: true))
            {
                field.IsEmail = true;
            }

            constraintsByPath[field.FieldPath] = field;
        }
    }

    private static MFieldConstraintDescriptor? ExtractParameterDataAnnotationConstraint(
        ParameterInfo paramInfo,
        MApiParameterDescriptor paramDesc)
    {
        RangeAttribute? rangeAttr = paramInfo.GetCustomAttribute<RangeAttribute>(inherit: true);
        MaxLengthAttribute? maxLenAttr = paramInfo.GetCustomAttribute<MaxLengthAttribute>(inherit: true);
        MinLengthAttribute? minLenAttr = paramInfo.GetCustomAttribute<MinLengthAttribute>(inherit: true);
        StringLengthAttribute? strLenAttr = paramInfo.GetCustomAttribute<StringLengthAttribute>(inherit: true);
        RegularExpressionAttribute? regexAttr = paramInfo.GetCustomAttribute<RegularExpressionAttribute>(inherit: true);
        RequiredAttribute? reqAttr = paramInfo.GetCustomAttribute<RequiredAttribute>(inherit: true);

        if (rangeAttr is null
            && maxLenAttr is null
            && minLenAttr is null
            && strLenAttr is null
            && regexAttr is null
            && reqAttr is null)
        {
            return null;
        }

        Type underlying = Nullable.GetUnderlyingType(paramInfo.ParameterType) ?? paramInfo.ParameterType;
        MFieldConstraintDescriptor descriptor = new()
        {
            FieldPath = paramDesc.Name,
            TypeName = underlying.FullName ?? underlying.Name,
            IsNotNull = reqAttr is not null,
            IsNotEmpty = reqAttr is { AllowEmptyStrings: false },
            IsSensitive = paramDesc.IsSensitive
        };

        if (rangeAttr is not null)
        {
            if (TryConvertToDecimal(rangeAttr.Minimum, out decimal minDec))
            {
                descriptor.GreaterThanOrEqual = minDec;
            }

            if (TryConvertToDecimal(rangeAttr.Maximum, out decimal maxDec))
            {
                descriptor.LessThanOrEqual = maxDec;
            }
        }

        if (maxLenAttr is { Length: > 0 })
        {
            descriptor.MaxLength = maxLenAttr.Length;
        }

        if (minLenAttr is { Length: >= 0 })
        {
            descriptor.MinLength = minLenAttr.Length;
        }

        if (strLenAttr is not null)
        {
            if (strLenAttr.MaximumLength > 0)
            {
                descriptor.MaxLength = MergeUpperInt(descriptor.MaxLength, strLenAttr.MaximumLength);
            }

            if (strLenAttr.MinimumLength > 0)
            {
                descriptor.MinLength = MergeLowerInt(descriptor.MinLength, strLenAttr.MinimumLength);
            }
        }

        if (regexAttr is not null && !string.IsNullOrWhiteSpace(regexAttr.Pattern))
        {
            descriptor.RegexPattern = regexAttr.Pattern;
        }

        return descriptor;
    }

    private static void MergeFluentValidationConstraints(
        IValidator validator,
        Type requestBodyType,
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath)
    {
        IValidatorDescriptor descriptor = validator.CreateDescriptor();
        foreach (IValidationRule rule in descriptor.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.PropertyName))
            {
                continue;
            }

            if (!constraintsByPath.TryGetValue(rule.PropertyName, out MFieldConstraintDescriptor? field))
            {
                Type memberType = rule.TypeToValidate
                    ?? requestBodyType.GetProperty(rule.PropertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.PropertyType
                    ?? typeof(string);
                Type underlying = Nullable.GetUnderlyingType(memberType) ?? memberType;

                field = new MFieldConstraintDescriptor
                {
                    FieldPath = rule.PropertyName,
                    TypeName = underlying.FullName ?? underlying.Name
                };
                constraintsByPath[rule.PropertyName] = field;
            }

            foreach (IRuleComponent component in rule.Components)
            {
                ApplyFluentPropertyValidator(component.Validator, field);
            }
        }
    }

    private static void ApplyFluentPropertyValidator(IPropertyValidator propValidator, MFieldConstraintDescriptor field)
    {
        if (propValidator is INotNullValidator)
        {
            field.IsNotNull = true;
        }

        if (propValidator is INotEmptyValidator)
        {
            field.IsNotNull = true;
            field.IsNotEmpty = true;
        }

        if (propValidator is ILengthValidator lengthVal)
        {
            if (lengthVal.Min > 0 || propValidator is IMinimumLengthValidator)
            {
                field.MinLength = MergeLowerInt(field.MinLength, lengthVal.Min);
                if (lengthVal.Min > 0)
                {
                    field.IsNotEmpty = true;
                }
            }

            if (lengthVal.Max >= 0)
            {
                field.MaxLength = MergeUpperInt(field.MaxLength, lengthVal.Max);
            }
        }

        if (propValidator is IComparisonValidator compVal && TryConvertToDecimal(compVal.ValueToCompare, out decimal compDec))
        {
            switch (compVal.Comparison)
            {
                case Comparison.GreaterThan:
                    field.GreaterThan = MergeLowerDecimal(field.GreaterThan, compDec);
                    break;
                case Comparison.GreaterThanOrEqual:
                    field.GreaterThanOrEqual = MergeLowerDecimal(field.GreaterThanOrEqual, compDec);
                    break;
                case Comparison.LessThan:
                    field.LessThan = MergeUpperDecimal(field.LessThan, compDec);
                    break;
                case Comparison.LessThanOrEqual:
                    field.LessThanOrEqual = MergeUpperDecimal(field.LessThanOrEqual, compDec);
                    break;
            }
        }

        if (propValidator is IBetweenValidator betweenVal)
        {
            bool isExclusive = string.Equals(propValidator.Name, "ExclusiveBetweenValidator", StringComparison.OrdinalIgnoreCase);
            if (TryConvertToDecimal(betweenVal.From, out decimal fromDec))
            {
                if (isExclusive)
                {
                    field.GreaterThan = MergeLowerDecimal(field.GreaterThan, fromDec);
                }
                else
                {
                    field.GreaterThanOrEqual = MergeLowerDecimal(field.GreaterThanOrEqual, fromDec);
                }
            }

            if (TryConvertToDecimal(betweenVal.To, out decimal toDec))
            {
                if (isExclusive)
                {
                    field.LessThan = MergeUpperDecimal(field.LessThan, toDec);
                }
                else
                {
                    field.LessThanOrEqual = MergeUpperDecimal(field.LessThanOrEqual, toDec);
                }
            }
        }

        if (propValidator is IRegularExpressionValidator regexVal && !string.IsNullOrWhiteSpace(regexVal.Expression))
        {
            field.RegexPattern ??= regexVal.Expression;
        }

        if (propValidator is IEmailValidator
            || string.Equals(propValidator.Name, "EmailValidator", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propValidator.Name, "AspNetCoreCompatibleEmailValidator", StringComparison.OrdinalIgnoreCase))
        {
            field.IsEmail = true;
        }
    }

    private static List<EfEntityModelEntry> CollectEfCoreEntityModels(
        IServiceProvider scopedProvider,
        List<RouteEndpoint> routeEndpoints,
        IMLog<ApiAnatomyScanner> logger)
    {
        HashSet<Type> candidateContextTypes = [];

        RegisteredHostServiceCatalog? catalog = scopedProvider.GetService<RegisteredHostServiceCatalog>();
        if (catalog is not null)
        {
            foreach (Type ctxType in catalog.DbContextTypes)
            {
                candidateContextTypes.Add(ctxType);
            }
        }

        HashSet<Assembly> candidateAssemblies = [];
        if (Assembly.GetEntryAssembly() is Assembly entryAsm)
        {
            candidateAssemblies.Add(entryAsm);
        }

        foreach (RouteEndpoint ep in routeEndpoints)
        {
            ControllerActionDescriptor? cad = ep.Metadata.GetMetadata<ControllerActionDescriptor>();
            if (cad is not null)
            {
                candidateAssemblies.Add(cad.ControllerTypeInfo.Assembly);
            }
            else if (ep.Metadata.GetMetadata<MethodInfo>()?.DeclaringType?.Assembly is Assembly minApiAsm)
            {
                candidateAssemblies.Add(minApiAsm);
            }
        }

        foreach (Assembly loadedAsm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (loadedAsm.IsDynamic)
            {
                continue;
            }

            string? name = loadedAsm.GetName().Name;
            if (name is null
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.", StringComparison.Ordinal)
                || string.Equals(name, "netstandard", StringComparison.Ordinal))
            {
                continue;
            }

            candidateAssemblies.Add(loadedAsm);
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
                logger.Debug("[ApiAnatomyScanner] Partial type load scanning DbContexts in {Assembly}: {Message}", asm.FullName, ex.Message);
                types = ex.Types.OfType<Type>().ToArray();
            }

            foreach (Type t in types)
            {
                if (!t.IsAbstract
                    && !t.IsGenericTypeDefinition
                    && typeof(DbContext).IsAssignableFrom(t)
                    && t != typeof(DbContext)
                    && t != typeof(MDbContext))
                {
                    candidateContextTypes.Add(t);
                }
            }
        }

        List<DbContext> resolvedContexts = [];
        HashSet<Type> seenContextRuntimeTypes = [];

        void TryResolveContext(Type serviceType)
        {
            try
            {
                if (scopedProvider.GetService(serviceType) is DbContext ctx
                    && seenContextRuntimeTypes.Add(ctx.GetType()))
                {
                    resolvedContexts.Add(ctx);
                }
            }
            catch (Exception ex)
            {
                logger.Warn(
                    "[ApiAnatomyScanner] Could not resolve DbContext {ContextType} during scan: {Message}",
                    serviceType.FullName,
                    ex.Message);
            }
        }

        foreach (Type ctxType in candidateContextTypes)
        {
            TryResolveContext(ctxType);
        }

        TryResolveContext(typeof(MDbContext));
        TryResolveContext(typeof(DbContext));

        Dictionary<Type, EfEntityModelEntry> entitiesByClrType = [];
        foreach (DbContext dbContext in resolvedContexts)
        {
            try
            {
                foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                {
                    Type clrType = entityType.ClrType;
                    if (entityType.IsOwned() || entitiesByClrType.ContainsKey(clrType))
                    {
                        continue;
                    }

                    StoreObjectIdentifier? tableId = StoreObjectIdentifier.Create(entityType, StoreObjectType.Table);
                    List<MDbColumnConstraintDescriptor> columns = [];

                    foreach (IProperty prop in entityType.GetProperties())
                    {
                        string columnName = (tableId.HasValue ? prop.GetColumnName(tableId.Value) : null)
                            ?? prop.GetColumnName()
                            ?? prop.Name;

                        columns.Add(new MDbColumnConstraintDescriptor
                        {
                            PropertyName = prop.Name,
                            ColumnName = columnName,
                            IsNullable = prop.IsNullable,
                            MaxLength = prop.GetMaxLength(),
                            IsPrimaryKey = prop.IsPrimaryKey()
                        });
                    }

                    bool isTenantScoped = IsEntityTenantScoped(clrType);
                    entitiesByClrType[clrType] = new EfEntityModelEntry(
                        clrType,
                        NormalizeEntityStem(clrType.Name),
                        isTenantScoped,
                        columns);
                }
            }
            catch (Exception ex)
            {
                logger.Warn(
                    "[ApiAnatomyScanner] Failed reading EF Core model from {ContextType}: {Message}",
                    dbContext.GetType().FullName,
                    ex.Message);
            }
        }

        return [.. entitiesByClrType.Values];
    }

    private static EfEntityModelEntry? CorrelateEfEntity(
        Type? requestBodyType,
        Type? unwrappedResponseType,
        Type? controllerType,
        List<EfEntityModelEntry> efEntities)
    {
        if (efEntities.Count == 0)
        {
            return null;
        }

        if (requestBodyType is not null)
        {
            EfEntityModelEntry? directBody = efEntities.FirstOrDefault(e => e.ClrType == requestBodyType);
            if (directBody is not null)
            {
                return directBody;
            }
        }

        if (unwrappedResponseType is not null)
        {
            EfEntityModelEntry? directResp = efEntities.FirstOrDefault(e => e.ClrType == unwrappedResponseType);
            if (directResp is not null)
            {
                return directResp;
            }
        }

        Type? genericControllerEntity = FindGenericControllerEntityType(controllerType);
        if (genericControllerEntity is not null)
        {
            EfEntityModelEntry? genericMatch = efEntities.FirstOrDefault(e => e.ClrType == genericControllerEntity);
            if (genericMatch is not null)
            {
                return genericMatch;
            }
        }

        List<string> candidateStems = [];
        if (requestBodyType is not null)
        {
            string bodyStem = StripKnownDtoAffixes(requestBodyType.Name);
            if (!string.IsNullOrWhiteSpace(bodyStem))
            {
                candidateStems.Add(NormalizeEntityStem(bodyStem));
            }
        }

        if (unwrappedResponseType is not null)
        {
            string respStem = StripKnownDtoAffixes(unwrappedResponseType.Name);
            if (!string.IsNullOrWhiteSpace(respStem))
            {
                candidateStems.Add(NormalizeEntityStem(respStem));
            }
        }

        if (controllerType is not null)
        {
            string ctrlStem = StripSuffix(controllerType.Name, "Controller");
            if (!string.IsNullOrWhiteSpace(ctrlStem))
            {
                candidateStems.Add(NormalizeEntityStem(ctrlStem));
            }
        }

        foreach (string stem in candidateStems)
        {
            EfEntityModelEntry? match = efEntities.FirstOrDefault(
                e => string.Equals(e.NormalizedStem, stem, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static IReadOnlyList<RuleWorkflowDescriptor> CollectRuleWorkflows(
        IServiceProvider scopedProvider,
        IMLog<ApiAnatomyScanner> logger)
    {
        IRuleSetStore? store = scopedProvider.GetService<IRuleSetStore>();
        if (store is null)
        {
            return [];
        }

        List<RuleWorkflowDescriptor> descriptors = [];
        try
        {
            IReadOnlyList<string> workflowNames = store.GetWorkflowsAsync().GetAwaiter().GetResult();
            foreach (string wfName in workflowNames)
            {
                string? json = store.GetAsync(wfName).GetAwaiter().GetResult();
                if (string.IsNullOrWhiteSpace(json))
                {
                    continue;
                }

                BoundaryExtractionResult extracted = FeelBoundaryExtractor.Extract(json);
                List<string> expressions = ExtractRawFeelExpressions(json);
                List<decimal> thresholds = extracted.Boundaries
                    .Select(static b => Convert.ToDecimal(b.ThresholdValue, CultureInfo.InvariantCulture))
                    .Distinct()
                    .OrderBy(static d => d)
                    .ToList();
                List<MExternalSinkDescriptor> connectorSinks = ExtractRuleFlowConnectorSinks(json, logger);

                descriptors.Add(new RuleWorkflowDescriptor(wfName, expressions, thresholds, connectorSinks));
            }
        }
        catch (Exception ex)
        {
            logger.Warn("[ApiAnatomyScanner] Failed reading workflows from IRuleSetStore: {Message}", ex.Message);
        }

        return descriptors;
    }

    private static List<string> ExtractRawFeelExpressions(string json)
    {
        List<string> results = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement graphRoot = root.TryGetProperty("flowGraph", out JsonElement fg) ? fg : root;

            if (graphRoot.TryGetProperty("nodes", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement node in nodes.EnumerateArray())
                {
                    if (!node.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (data.TryGetProperty("condition", out JsonElement cond) && cond.ValueKind == JsonValueKind.String)
                    {
                        string? s = cond.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            results.Add(s);
                        }
                    }

                    if (data.TryGetProperty("expression", out JsonElement expr))
                    {
                        if (expr.ValueKind == JsonValueKind.String)
                        {
                            string? s = expr.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                results.Add(s);
                            }
                        }
                        else if (expr.ValueKind == JsonValueKind.Object
                            && expr.TryGetProperty("body", out JsonElement body)
                            && body.ValueKind == JsonValueKind.String)
                        {
                            string? s = body.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                results.Add(s);
                            }
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON raw expression string
            if (!string.IsNullOrWhiteSpace(json))
            {
                results.Add(json);
            }
        }

        return results;
    }

    private static List<MExternalSinkDescriptor> ExtractRuleFlowConnectorSinks(string json, IMLog<ApiAnatomyScanner> logger)
    {
        List<MExternalSinkDescriptor> sinks = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement graphRoot = root.TryGetProperty("flowGraph", out JsonElement fg) ? fg : root;
            if (graphRoot.TryGetProperty("nodes", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement node in nodes.EnumerateArray())
                {
                    if (!node.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (data.TryGetProperty("connectorType", out JsonElement connType) && connType.ValueKind == JsonValueKind.String)
                    {
                        string rawConnector = connType.GetString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(rawConnector))
                        {
                            continue;
                        }

                        string sinkKind = rawConnector.ToLowerInvariant() switch
                        {
                            "http" or "rest" or "webhook" => "Http",
                            "sql" or "postgres" or "mssql" or "database" => "Sql",
                            "amqp" or "kafka" or "rabbitmq" or "messagebus" => "MessageBus",
                            _ => rawConnector
                        };

                        string target = node.TryGetProperty("label", out JsonElement lbl) && lbl.ValueKind == JsonValueKind.String
                            ? lbl.GetString() ?? rawConnector
                            : rawConnector;

                        sinks.Add(new MExternalSinkDescriptor
                        {
                            SinkKind = sinkKind,
                            TargetName = target
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.Debug("[ApiAnatomyScanner] Ignored non-graph ruleset JSON while scanning connector sinks: {Message}", ex.Message);
        }

        return sinks;
    }

    private static MRuleFlowEndpointSummary? ExtractLayer5RuleEngineAndSinks(
        IServiceProvider scopedProvider,
        Type? controllerType,
        MMediatorAuthMetadata? mediator,
        string? mappedEntityTypeName,
        IReadOnlyList<RuleWorkflowDescriptor> workflows,
        IMLog<ApiAnatomyScanner> logger)
    {
        List<string> matchedWorkflowNames = [];
        List<string> feelExpressions = [];
        List<decimal> thresholds = [];
        List<MExternalSinkDescriptor> sinks = [];

        string? ctrlStem = controllerType is not null ? Singularize(StripSuffix(controllerType.Name, "Controller")) : null;
        string? entityShortName = mappedEntityTypeName?.Split('.').LastOrDefault();

        foreach (RuleWorkflowDescriptor wf in workflows)
        {
            bool matches = (ctrlStem is not null && wf.WorkflowName.Contains(ctrlStem, StringComparison.OrdinalIgnoreCase))
                || (entityShortName is not null && wf.WorkflowName.Contains(entityShortName, StringComparison.OrdinalIgnoreCase))
                || workflows.Count <= 3;

            if (matches)
            {
                matchedWorkflowNames.Add(wf.WorkflowName);
                feelExpressions.AddRange(wf.FeelExpressions);
                thresholds.AddRange(wf.NumericThresholds);
                sinks.AddRange(wf.ConnectorSinks);
            }
        }

        InspectConstructorSinks(controllerType, sinks);
        if (mediator is not null)
        {
            InspectMediatorHandlerSinks(scopedProvider, mediator.RequestTypeName, sinks, logger);
        }

        if (matchedWorkflowNames.Count == 0 && feelExpressions.Count == 0 && sinks.Count == 0)
        {
            return null;
        }

        return new MRuleFlowEndpointSummary
        {
            WorkflowNames = matchedWorkflowNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            FeelExpressions = feelExpressions.Distinct(StringComparer.Ordinal).ToList(),
            NumericThresholds = thresholds.Distinct().OrderBy(static d => d).ToList(),
            ExternalSinks = sinks
                .GroupBy(static s => $"{s.SinkKind}:{s.TargetName}", StringComparer.OrdinalIgnoreCase)
                .Select(static g => g.First())
                .ToList()
        };
    }

    private static void InspectConstructorSinks(Type? implementationType, List<MExternalSinkDescriptor> sinks)
    {
        if (implementationType is null)
        {
            return;
        }

        foreach (ConstructorInfo ctor in implementationType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (ParameterInfo p in ctor.GetParameters())
            {
                Type pt = p.ParameterType;
                if (pt == typeof(HttpClient) || pt == typeof(IHttpClientFactory))
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "Http", TargetName = pt.Name });
                }
                else if (typeof(IBackgroundJobScheduler).IsAssignableFrom(pt))
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "BackgroundJob", TargetName = pt.Name });
                }
                else if (pt.IsGenericType && pt.GetGenericTypeDefinition() == typeof(IMessageRouter<>))
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "MessageBus", TargetName = pt.GetGenericArguments()[0].Name });
                }
                else if (typeof(DbContext).IsAssignableFrom(pt))
                {
                    sinks.Add(new MExternalSinkDescriptor { SinkKind = "Sql", TargetName = pt.Name });
                }
            }
        }
    }

    private static void InspectMediatorHandlerSinks(
        IServiceProvider scopedProvider,
        string requestTypeName,
        List<MExternalSinkDescriptor> sinks,
        IMLog<ApiAnatomyScanner> logger)
    {
        try
        {
            Type? reqType = AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic)
                .Select(a => a.GetType(requestTypeName, throwOnError: false))
                .FirstOrDefault(static t => t is not null);
            if (reqType is null)
            {
                return;
            }

            Type? reqIface = FindClosedGenericInterface(reqType, typeof(IRequest<>));
            if (reqIface is null)
            {
                return;
            }

            Type respType = reqIface.GetGenericArguments()[0];
            Type handlerServiceType = typeof(IRequestHandler<,>).MakeGenericType(reqType, respType);
            object? handler = scopedProvider.GetService(handlerServiceType);
            if (handler is not null)
            {
                InspectConstructorSinks(handler.GetType(), sinks);
            }
        }
        catch (Exception ex)
        {
            logger.Debug("[ApiAnatomyScanner] Could not inspect Mediator handler sinks for {RequestType}: {Message}", requestTypeName, ex.Message);
        }
    }

    private static Type? ResolveUnwrappedResponseType(
        RouteEndpoint routeEndpoint,
        MethodInfo? methodInfo,
        Type? controllerType)
    {
        Type? candidate = methodInfo?.ReturnType;

        if (candidate is not null)
        {
            candidate = UnwrapResponseWrappers(candidate);
        }

        if (candidate is null || IsUntypedActionReturn(candidate))
        {
            IApiResponseMetadataProvider? produces2xx = routeEndpoint.Metadata
                .GetOrderedMetadata<IApiResponseMetadataProvider>()
                .FirstOrDefault(static m => m.StatusCode is >= 200 and < 300 && m.Type is not null && m.Type != typeof(void));

            if (produces2xx?.Type is Type producesType)
            {
                candidate = UnwrapResponseWrappers(producesType);
            }
        }

        if ((candidate is null || IsUntypedActionReturn(candidate))
            && methodInfo is not null
            && !string.Equals(methodInfo.Name, "Delete", StringComparison.OrdinalIgnoreCase))
        {
            Type? genericEntity = FindGenericControllerEntityType(controllerType);
            if (genericEntity is not null)
            {
                candidate = genericEntity;
            }
        }

        return candidate is not null && !IsUntypedActionReturn(candidate) ? candidate : null;
    }

    private static Type UnwrapResponseWrappers(Type type)
    {
        Type current = type;
        int guard = 0;
        while (guard++ < 8)
        {
            if (current.IsArray && current.GetElementType() is Type elemType && elemType != typeof(byte))
            {
                current = elemType;
                continue;
            }

            if (!current.IsGenericType)
            {
                break;
            }

            Type def = current.GetGenericTypeDefinition();
            if (def == typeof(Task<>)
                || def == typeof(ValueTask<>)
                || def == typeof(ActionResult<>)
                || def == typeof(MResponse<>)
                || def == typeof(MPagedResult<>)
                || def == typeof(IEnumerable<>)
                || def == typeof(IReadOnlyList<>)
                || def == typeof(IReadOnlyCollection<>)
                || def == typeof(ICollection<>)
                || def == typeof(IList<>)
                || def == typeof(List<>)
                || string.Equals(def.Name, "PagedResult`1", StringComparison.Ordinal))
            {
                current = current.GetGenericArguments()[0];
                continue;
            }

            break;
        }

        return Nullable.GetUnderlyingType(current) ?? current;
    }

    private static bool IsUntypedActionReturn(Type type)
    {
        return type == typeof(void)
            || type == typeof(Task)
            || type == typeof(ValueTask)
            || type == typeof(object)
            || typeof(IActionResult).IsAssignableFrom(type)
            || typeof(IResult).IsAssignableFrom(type)
            || type == typeof(HttpResponseMessage);
    }

    private static string ResolveBindingSource(
        BindingSource? mvcSource,
        ParameterInfo? paramInfo,
        string paramName,
        Type paramType,
        string httpMethod,
        HashSet<string> routeParameterNames)
    {
        if (mvcSource is not null)
        {
            if (mvcSource == BindingSource.Path)
            {
                return "Route";
            }

            if (mvcSource == BindingSource.Body)
            {
                return "Body";
            }

            if (mvcSource == BindingSource.Header)
            {
                return "Header";
            }

            if (mvcSource == BindingSource.Services || mvcSource == BindingSource.Special)
            {
                return "Services";
            }

            if (mvcSource == BindingSource.Query)
            {
                return "Query";
            }
        }

        if (paramInfo is not null)
        {
            if (paramInfo.IsDefined(typeof(FromServicesAttribute), inherit: true))
            {
                return "Services";
            }

            if (paramInfo.IsDefined(typeof(FromBodyAttribute), inherit: true))
            {
                return "Body";
            }

            if (paramInfo.IsDefined(typeof(FromRouteAttribute), inherit: true))
            {
                return "Route";
            }

            if (paramInfo.IsDefined(typeof(FromHeaderAttribute), inherit: true))
            {
                return "Header";
            }

            if (paramInfo.IsDefined(typeof(FromQueryAttribute), inherit: true))
            {
                return "Query";
            }
        }

        if (routeParameterNames.Contains(paramName))
        {
            return "Route";
        }

        if (IsComplexDtoType(paramType) && httpMethod is "POST" or "PUT" or "PATCH")
        {
            return "Body";
        }

        return "Query";
    }

    private static bool IsIgnoredSpecialParameterType(Type paramType)
    {
        return paramType == typeof(CancellationToken)
            || typeof(HttpContext).IsAssignableFrom(paramType)
            || typeof(HttpRequest).IsAssignableFrom(paramType)
            || typeof(HttpResponse).IsAssignableFrom(paramType)
            || typeof(System.Security.Claims.ClaimsPrincipal).IsAssignableFrom(paramType);
    }

    private static bool IsComplexDtoType(Type type)
    {
        Type unwrapped = Nullable.GetUnderlyingType(type) ?? type;
        return !unwrapped.IsPrimitive
            && !unwrapped.IsEnum
            && unwrapped != typeof(string)
            && unwrapped != typeof(decimal)
            && unwrapped != typeof(Guid)
            && unwrapped != typeof(DateTime)
            && unwrapped != typeof(DateTimeOffset)
            && unwrapped != typeof(DateOnly)
            && unwrapped != typeof(TimeOnly)
            && unwrapped != typeof(TimeSpan)
            && unwrapped != typeof(Uri)
            && unwrapped != typeof(byte[])
            && !typeof(IFormFile).IsAssignableFrom(unwrapped);
    }

    private static Type UnwrapCollectionAndNullable(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsArray && t.GetElementType() is Type elem && elem != typeof(byte))
        {
            return Nullable.GetUnderlyingType(elem) ?? elem;
        }

        if (t.IsGenericType)
        {
            Type def = t.GetGenericTypeDefinition();
            if (def == typeof(IEnumerable<>)
                || def == typeof(IReadOnlyList<>)
                || def == typeof(IReadOnlyCollection<>)
                || def == typeof(ICollection<>)
                || def == typeof(IList<>)
                || def == typeof(List<>))
            {
                Type inner = t.GetGenericArguments()[0];
                return Nullable.GetUnderlyingType(inner) ?? inner;
            }
        }

        return t;
    }

    private static bool IsNullableReferenceParameter(ParameterInfo paramInfo)
    {
        if (paramInfo.ParameterType.IsValueType)
        {
            return Nullable.GetUnderlyingType(paramInfo.ParameterType) is not null;
        }

        NullabilityInfoContext ctx = new();
        return ctx.Create(paramInfo).ReadState == NullabilityState.Nullable;
    }

    private static bool HasSensitiveMembers(Type type)
    {
        if (type.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true))
        {
            return true;
        }

        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectSensitivePropertyNames(Type? type, HashSet<string> sink)
    {
        if (type is null)
        {
            return;
        }

        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.IsDefined(typeof(MTraceSensitiveAttribute), inherit: true))
            {
                sink.Add(prop.Name);
            }
        }
    }

    private static bool IsEntityTenantScoped(Type entityType)
    {
        if (typeof(ITenantScoped).IsAssignableFrom(entityType)
            || typeof(Muonroi.Tenancy.Core.Legacy.ITenantScoped).IsAssignableFrom(entityType))
        {
            return true;
        }

        return entityType.GetInterfaces().Any(
            static i => string.Equals(i.Name, "ITenantScoped", StringComparison.Ordinal)
                || string.Equals(i.Name, "IMustHaveTenant", StringComparison.Ordinal));
    }

    private static Type? FindGenericControllerEntityType(Type? controllerType)
    {
        Type? current = controllerType;
        while (current is not null && current != typeof(object))
        {
            if (current.IsGenericType)
            {
                Type def = current.GetGenericTypeDefinition();
                if (string.Equals(def.Name, "MGenericController`2", StringComparison.Ordinal)
                    || string.Equals(def.Name, "MGenericController`1", StringComparison.Ordinal))
                {
                    Type candidate = current.GetGenericArguments()[0];
                    if (typeof(MEntity).IsAssignableFrom(candidate))
                    {
                        return candidate;
                    }
                }
            }

            current = current.BaseType;
        }

        return null;
    }

    private static Type? FindClosedGenericBaseType(Type? type, Type openGenericBase)
    {
        Type? current = type;
        while (current is not null && current != typeof(object))
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == openGenericBase)
            {
                return current;
            }

            current = current.BaseType;
        }

        return null;
    }

    private static Type? FindClosedGenericInterface(Type type, Type openGenericInterface)
    {
        if (type.IsInterface && type.IsGenericType && type.GetGenericTypeDefinition() == openGenericInterface)
        {
            return type;
        }

        return type.GetInterfaces().FirstOrDefault(
            i => i.IsGenericType && i.GetGenericTypeDefinition() == openGenericInterface);
    }

    private static HashSet<string> ExtractRouteParameterNames(string routeTemplate)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(routeTemplate, @"\{([^}:?*=]+)"))
        {
            if (m.Groups.Count > 1 && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
            {
                names.Add(m.Groups[1].Value);
            }
        }

        return names;
    }

    private static string NormalizeRouteTemplate(string rawRoute)
    {
        string trimmed = rawRoute.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return "/";
        }

        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    private static bool IsInfrastructureSwaggerRoute(string normalizedRoute)
    {
        return normalizedRoute.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase)
            || normalizedRoute.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeEntityStem(string name)
    {
        string stripped = StripSuffix(name, "Entity");
        return Singularize(stripped);
    }

    private static string StripKnownDtoAffixes(string rawName)
    {
        string current = rawName;
        bool changed = true;
        while (changed && current.Length > 2)
        {
            changed = false;
            foreach (string affix in DtoAffixesToStrip)
            {
                if (current.EndsWith(affix, StringComparison.OrdinalIgnoreCase) && current.Length > affix.Length)
                {
                    current = current[..^affix.Length];
                    changed = true;
                }
                else if (current.StartsWith(affix, StringComparison.OrdinalIgnoreCase) && current.Length > affix.Length)
                {
                    current = current[affix.Length..];
                    changed = true;
                }
            }
        }

        return Singularize(current);
    }

    private static string StripSuffix(string value, string suffix)
    {
        return value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && value.Length > suffix.Length
            ? value[..^suffix.Length]
            : value;
    }

    private static string Singularize(string word)
    {
        if (word.Length <= 3)
        {
            return word;
        }

        if (word.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && word.Length > 4)
        {
            return word[..^3] + "y";
        }

        if (word.EndsWith("ses", StringComparison.OrdinalIgnoreCase)
            || word.EndsWith("xes", StringComparison.OrdinalIgnoreCase)
            || word.EndsWith("zes", StringComparison.OrdinalIgnoreCase))
        {
            return word[..^2];
        }

        if (word.EndsWith('s') && !word.EndsWith("ss", StringComparison.OrdinalIgnoreCase) && !word.EndsWith("us", StringComparison.OrdinalIgnoreCase))
        {
            return word[..^1];
        }

        return word;
    }

    private static int MergeLowerInt(int? existing, int candidate)
        => existing.HasValue ? Math.Max(existing.Value, candidate) : candidate;

    private static int MergeUpperInt(int? existing, int candidate)
        => existing.HasValue ? Math.Min(existing.Value, candidate) : candidate;

    private static decimal MergeLowerDecimal(decimal? existing, decimal candidate)
        => existing.HasValue ? Math.Max(existing.Value, candidate) : candidate;

    private static decimal MergeUpperDecimal(decimal? existing, decimal candidate)
        => existing.HasValue ? Math.Min(existing.Value, candidate) : candidate;

    private static bool TryConvertToDecimal(object? value, out decimal result)
    {
        result = 0m;
        if (value is null)
        {
            return false;
        }

        return value switch
        {
            decimal d => (result = d) == d,
            int i => (result = i) == i,
            long l => (result = l) == l,
            short s => (result = s) == s,
            byte b => (result = b) == b,
            double db when !double.IsNaN(db) && !double.IsInfinity(db) => decimal.TryParse(
                db.ToString(CultureInfo.InvariantCulture),
                NumberStyles.Any,
                CultureInfo.InvariantCulture,
                out result),
            float fl when !float.IsNaN(fl) && !float.IsInfinity(fl) => decimal.TryParse(
                fl.ToString(CultureInfo.InvariantCulture),
                NumberStyles.Any,
                CultureInfo.InvariantCulture,
                out result),
            string str => decimal.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out result),
            _ => false
        };
    }

    private sealed record EfEntityModelEntry(
        Type ClrType,
        string NormalizedStem,
        bool IsTenantScoped,
        IReadOnlyList<MDbColumnConstraintDescriptor> Columns);

    private sealed record RuleWorkflowDescriptor(
        string WorkflowName,
        IReadOnlyList<string> FeelExpressions,
        IReadOnlyList<decimal> NumericThresholds,
        IReadOnlyList<MExternalSinkDescriptor> ConnectorSinks);
}
