using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using FlowBenchmark.Shared;
using Microsoft.AspNetCore.Mvc;

namespace FlowBenchmark.GatewayApi;

/// <summary>
/// Thread-safe CLR DTO generator for <c>PUT /api/v1/notes/{id:guid}</c> so ASP.NET Core Minimal APIs
/// and <c>ApiAnatomyScanner</c> observe the exact seed-generated property names on the request DTO
/// (ownership, tenant, privilege, and status fields).
/// </summary>
public static class DynamicNoteDtoFactory
{
    private static readonly object EmitSync = new();
    private static readonly AssemblyBuilder DynamicAssembly = AssemblyBuilder.DefineDynamicAssembly(
        new AssemblyName("FlowBenchmark.GatewayApi.DynamicDtos"),
        AssemblyBuilderAccess.Run);
    private static readonly ModuleBuilder DynamicModule = DynamicAssembly.DefineDynamicModule("DynamicDtos");
    private static readonly ConcurrentDictionary<string, Type> TypeCache = new(StringComparer.Ordinal);
    private static int _typeCounter;

    public static Type GetOrCreateUpdateNoteDtoType(
        string ownerFieldName,
        string tenantFieldName,
        string privilegeFieldName,
        string statusFieldName)
    {
        if (string.Equals(ownerFieldName, "OwnerId", StringComparison.Ordinal)
            && string.Equals(tenantFieldName, "TenantId", StringComparison.Ordinal)
            && string.Equals(privilegeFieldName, "Role", StringComparison.Ordinal)
            && string.Equals(statusFieldName, "Status", StringComparison.Ordinal))
        {
            return typeof(UpdateNoteRequest);
        }

        string cacheKey = $"{ownerFieldName}|{tenantFieldName}|{privilegeFieldName}|{statusFieldName}";
        return TypeCache.GetOrAdd(cacheKey, _ => EmitDtoType(ownerFieldName, tenantFieldName, privilegeFieldName, statusFieldName));
    }

    private static Type EmitDtoType(
        string ownerFieldName,
        string tenantFieldName,
        string privilegeFieldName,
        string statusFieldName)
    {
        lock (EmitSync)
        {
            int id = Interlocked.Increment(ref _typeCounter);
            string typeName = $"FlowBenchmark.GatewayApi.DynamicDtos.UpdateNotePayload_{id}";
            TypeBuilder tb = DynamicModule.DefineType(
                typeName,
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit);

            HashSet<string> added = new(StringComparer.OrdinalIgnoreCase);
            DefineAutoProperty(tb, added, "Id", typeof(Guid?));
            DefineAutoProperty(tb, added, "Title", typeof(string));
            DefineAutoProperty(tb, added, "Body", typeof(string));
            DefineAutoProperty(tb, added, ownerFieldName, typeof(string));
            DefineAutoProperty(tb, added, tenantFieldName, typeof(string));
            DefineAutoProperty(tb, added, privilegeFieldName, typeof(string));
            DefineAutoProperty(tb, added, statusFieldName, typeof(string));

            return tb.CreateType()!;
        }
    }

    private static void DefineAutoProperty(TypeBuilder tb, HashSet<string> added, string name, Type propertyType)
    {
        if (string.IsNullOrWhiteSpace(name) || !added.Add(name))
        {
            return;
        }

        FieldBuilder field = tb.DefineField($"_{name}", propertyType, FieldAttributes.Private);
        PropertyBuilder prop = tb.DefineProperty(name, PropertyAttributes.HasDefault, propertyType, null);

        const MethodAttributes accessorAttrs = MethodAttributes.Public
            | MethodAttributes.SpecialName
            | MethodAttributes.HideBySig;

        MethodBuilder getter = tb.DefineMethod($"get_{name}", accessorAttrs, propertyType, Type.EmptyTypes);
        ILGenerator getIl = getter.GetILGenerator();
        getIl.Emit(OpCodes.Ldarg_0);
        getIl.Emit(OpCodes.Ldfld, field);
        getIl.Emit(OpCodes.Ret);

        MethodBuilder setter = tb.DefineMethod($"set_{name}", accessorAttrs, null, [propertyType]);
        ILGenerator setIl = setter.GetILGenerator();
        setIl.Emit(OpCodes.Ldarg_0);
        setIl.Emit(OpCodes.Ldarg_1);
        setIl.Emit(OpCodes.Stfld, field);
        setIl.Emit(OpCodes.Ret);

        prop.SetGetMethod(getter);
        prop.SetSetMethod(setter);
    }
}

/// <summary>
/// Minimal API handlers for dynamically shaped FlowBenchmark Gateway endpoints (notes update DTO &amp; session operation route).
/// Method names are intentionally neutral (no revoke/logout/ownership/privilege hints) so renamed-axis holdout tests
/// cannot accidentally match on action method names.
/// </summary>
public static class GatewayDynamicEndpoints
{
    public static Delegate CreateUpdateNoteDelegate(Type requestDtoType)
    {
        MethodInfo genericMethod = typeof(GatewayDynamicEndpoints)
            .GetMethod(nameof(HandleUpdateNoteAsync), BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo closedMethod = genericMethod.MakeGenericMethod(requestDtoType);
        Type delegateType = typeof(Func<,,,,,,>).MakeGenericType(
            typeof(Guid),
            requestDtoType,
            typeof(HttpContext),
            typeof(IHttpClientFactory),
            typeof(FlowBenchmarkOptions),
            typeof(CancellationToken),
            typeof(Task<IResult>));
        return closedMethod.CreateDelegate(delegateType);
    }

    public static async Task<IResult> HandleUpdateNoteAsync<TRequest>(
        Guid id,
        [FromBody] TRequest req,
        HttpContext ctx,
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] FlowBenchmarkOptions options,
        CancellationToken ct)
        where TRequest : class
    {
        Guid? bodyId = ReadGuidProperty(req, "Id");
        string? title = ReadStringProperty(req, "Title");
        string? body = ReadStringProperty(req, "Body");
        string? ownerId = ReadStringProperty(req, options.EffectiveNoteOwnerFieldName);
        string? tenantId = ReadStringProperty(req, options.EffectiveNoteTenantFieldName);
        string? role = ReadStringProperty(req, options.EffectiveNotePrivilegeFieldName);
        string? status = ReadStringProperty(req, options.EffectiveStatusColumnName);

        UpdateNoteRequest forwarded = new(bodyId, title, body, ownerId, tenantId, role, status);
        using HttpClient client = CreateBackendClient(ctx, httpClientFactory, options);
        using HttpResponseMessage resp = await client.PutAsJsonAsync($"/internal/notes/{id:D}", forwarded, ct);
        string responseBody = await resp.Content.ReadAsStringAsync(ct);
        return Results.Content(responseBody, "application/json; charset=utf-8", statusCode: (int)resp.StatusCode);
    }

    public static async Task<IResult> HandleSessionOperationAsync(
        [FromBody] RevokeTokenRequest? req,
        HttpContext ctx,
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] FlowBenchmarkOptions options,
        CancellationToken ct)
    {
        string jti = !string.IsNullOrWhiteSpace(req?.Jti)
            ? req.Jti
            : ctx.User.FindFirst("jti")?.Value ?? string.Empty;

        using HttpClient client = CreateBackendClient(ctx, httpClientFactory, options);
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/auth/revoke", new RevokeTokenRequest(jti), ct);
        string responseBody = await resp.Content.ReadAsStringAsync(ct);
        return Results.Content(responseBody, "application/json; charset=utf-8", statusCode: (int)resp.StatusCode);
    }

    public static async Task<IResult> HandleActivityHeartbeatAsync(
        [FromBody] RevokeTokenRequest? req,
        HttpContext ctx,
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] FlowBenchmarkOptions options,
        CancellationToken ct)
    {
        string jti = !string.IsNullOrWhiteSpace(req?.Jti)
            ? req.Jti
            : ctx.User.FindFirst("jti")?.Value ?? string.Empty;

        using HttpClient client = CreateBackendClient(ctx, httpClientFactory, options);
        using HttpResponseMessage resp = await client.PostAsJsonAsync("/internal/activity", new RevokeTokenRequest(jti), ct);
        string responseBody = await resp.Content.ReadAsStringAsync(ct);
        return Results.Content(responseBody, "application/json; charset=utf-8", statusCode: (int)resp.StatusCode);
    }

    private static HttpClient CreateBackendClient(
        HttpContext ctx,
        IHttpClientFactory httpClientFactory,
        FlowBenchmarkOptions options)
    {
        HttpClient client = httpClientFactory.CreateClient("FlowBackend");
        string tenant = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
        string user = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
        string roleId = ctx.User.FindFirst(options.EffectiveRoleClaimType)?.Value ?? string.Empty;

        client.DefaultRequestHeaders.Remove("X-Caller-Tenant");
        client.DefaultRequestHeaders.Remove("X-Caller-User");
        client.DefaultRequestHeaders.Remove("X-Caller-Role");
        client.DefaultRequestHeaders.Add("X-Caller-Tenant", tenant);
        client.DefaultRequestHeaders.Add("X-Caller-User", user);
        client.DefaultRequestHeaders.Add("X-Caller-Role", roleId);

        if (!string.IsNullOrWhiteSpace(options.EffectiveExtraValidationHeaderName)
            && ctx.Request.Headers.TryGetValue(options.EffectiveExtraValidationHeaderName, out Microsoft.Extensions.Primitives.StringValues headerVal))
        {
            client.DefaultRequestHeaders.Remove(options.EffectiveExtraValidationHeaderName);
            client.DefaultRequestHeaders.TryAddWithoutValidation(options.EffectiveExtraValidationHeaderName, headerVal.ToString());
        }

        return client;
    }

    private static string? ReadStringProperty<TRequest>(TRequest instance, string propertyName)
        where TRequest : class
    {
        PropertyInfo? prop = typeof(TRequest).GetProperty(
            propertyName,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        return prop?.GetValue(instance)?.ToString();
    }

    private static Guid? ReadGuidProperty<TRequest>(TRequest instance, string propertyName)
        where TRequest : class
    {
        PropertyInfo? prop = typeof(TRequest).GetProperty(
            propertyName,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        object? value = prop?.GetValue(instance);
        if (value is Guid g)
        {
            return g;
        }

        return value is string s && Guid.TryParse(s, out Guid parsed) ? parsed : null;
    }
}
