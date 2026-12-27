using System.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

public sealed partial class PrivilegeEscalationAndImpersonationPack
{
    /// <summary>
    /// Host property key populated by <see cref="StatefulCrudAttackRunner"/> with the live shared-membership
    /// hierarchy primary keys (normalized table name -&gt; PK value) so role-policy probes can address a resource
    /// accessible to both regular and role-lacking personas without tripping object-access filters.
    /// </summary>
    internal const string SharedMembershipPksPropertyKey = "Muonroi.EnterpriseSecurity.SharedMembershipPks";

    private static readonly string[] RoleClaimTypeCandidates =
    [
        ClaimTypes.Role,
        "role",
        "roles"
    ];

    internal sealed class AppAuthorizationModel
    {
        public Dictionary<string, HashSet<string>> PolicyAllowedRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> AllKnownRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> AllDisallowedRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<string> GetRolesForPolicy(string policyName) =>
            PolicyAllowedRoles.TryGetValue(policyName, out HashSet<string>? roles)
                ? roles
                : [];
    }

    private enum ModelRolePersonaMode
    {
        LackingRoles = 0,
        HoldingDisallowedRoles = 1
    }

    private sealed record ModelRolePersonaSpec(
        ModelRolePersonaMode Mode,
        IReadOnlyList<string> TargetRoles)
    {
        public string CacheKey =>
            $"{Mode}:{string.Join(",", TargetRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}";

        public string DisplayLabel => Mode == ModelRolePersonaMode.LackingRoles
            ? $"ModelRolePersona(Without:{string.Join(",", TargetRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))})"
            : $"ModelRolePersona(WithDisallowed:{string.Join(",", TargetRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))})";
    }

    private sealed record CreatedSyntheticRoleUserCleanup(
        Type DbContextType,
        string? UserSchemaName,
        string UserTableName,
        string UserPkColumn,
        string UserPkValue,
        List<(string? SchemaName, string TableName, string UserFkColumn)> JoinTables);

    private sealed record ResolvedModelRolePersona(
        bool UseExistingPersona,
        SecurityPersonaDescriptor ExistingPersona,
        string? SynthesizedBearerToken,
        string? SynthesizedUserId,
        string? SynthesizedUserName,
        string DisplayLabel,
        string ProofSource,
        string ProofDetail,
        CreatedSyntheticRoleUserCleanup? Cleanup = null);

    private sealed record LiveJwtSigningConfig(
        SigningCredentials Credentials,
        string Algorithm,
        string? Issuer,
        string? Audience,
        string NameClaimType,
        string RoleClaimType);

    internal static AppAuthorizationModel DiscoverAppAuthorizationModel(
        IServiceProvider? hostServices,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions? securityOptions = null,
        IReadOnlyDictionary<string, HashSet<string>>? dbRoleIdToNames = null,
        IMLog<PrivilegeEscalationAndImpersonationPack>? logger = null)
    {
        AppAuthorizationModel model = new();

        if (dbRoleIdToNames is not null)
        {
            foreach (HashSet<string> names in dbRoleIdToNames.Values)
            {
                foreach (string name in names)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        model.AllKnownRoles.Add(name.Trim());
                    }
                }
            }
        }

        HashSet<string> referencedPolicies = new(StringComparer.OrdinalIgnoreCase);
        HashSet<Type> inspectedControllers = [];

        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            foreach (string pol in ep.EndpointAuth.Policies)
            {
                if (!string.IsNullOrWhiteSpace(pol))
                {
                    referencedPolicies.Add(pol.Trim());
                }
            }

            foreach (string role in ep.EndpointAuth.Roles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    model.AllKnownRoles.Add(role.Trim());
                }
            }

            if (ep.Mediator is not null)
            {
                foreach (string role in ep.Mediator.Roles)
                {
                    if (!string.IsNullOrWhiteSpace(role))
                    {
                        model.AllKnownRoles.Add(role.Trim());
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(ep.Transport.ControllerTypeName))
            {
                Type? controllerType = EndpointPayloadSynthesizer.ResolveClrType(ep.Transport.ControllerTypeName);
                if (controllerType is not null && inspectedControllers.Add(controllerType))
                {
                    InspectAttributesForAuthorizationModel(controllerType.GetCustomAttributes(inherit: true), referencedPolicies, model);
                    foreach (MethodInfo method in controllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        InspectAttributesForAuthorizationModel(method.GetCustomAttributes(inherit: true), referencedPolicies, model);
                    }
                }
            }
        }

        IOptions<AuthorizationOptions>? authOptionsWrapper = hostServices?.GetService<IOptions<AuthorizationOptions>>();
        AuthorizationOptions? authOptions = authOptionsWrapper?.Value;
        if (authOptions is not null)
        {
            // Also inspect any registered policy names stored in AuthorizationOptions' internal PolicyMap when present.
            try
            {
                PropertyInfo? policyMapProp = typeof(AuthorizationOptions).GetProperty(
                    "PolicyMap",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (policyMapProp?.GetValue(authOptions) is System.Collections.IDictionary policyMap)
                {
                    foreach (object? key in policyMap.Keys)
                    {
                        if (key is string pName && !string.IsNullOrWhiteSpace(pName))
                        {
                            referencedPolicies.Add(pName.Trim());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Debug(
                    "[PrivilegeEscalationAndImpersonationPack] Could not reflect AuthorizationOptions.PolicyMap: {Message}",
                    ex.Message);
            }

            foreach (string policyName in referencedPolicies)
            {
                try
                {
                    AuthorizationPolicy? policy = authOptions.GetPolicy(policyName);
                    if (policy is null)
                    {
                        continue;
                    }

                    HashSet<string> allowedRoles = new(StringComparer.OrdinalIgnoreCase);
                    foreach (IAuthorizationRequirement req in policy.Requirements)
                    {
                        if (req is RolesAuthorizationRequirement roleReq && roleReq.AllowedRoles is not null)
                        {
                            foreach (string role in roleReq.AllowedRoles)
                            {
                                if (!string.IsNullOrWhiteSpace(role))
                                {
                                    string trimmed = role.Trim();
                                    allowedRoles.Add(trimmed);
                                    model.AllKnownRoles.Add(trimmed);
                                }
                            }
                        }
                        else if (req is ClaimsAuthorizationRequirement claimReq
                            && RoleClaimTypeCandidates.Any(c => string.Equals(c, claimReq.ClaimType, StringComparison.OrdinalIgnoreCase))
                            && claimReq.AllowedValues is not null)
                        {
                            foreach (string role in claimReq.AllowedValues)
                            {
                                if (!string.IsNullOrWhiteSpace(role))
                                {
                                    string trimmed = role.Trim();
                                    allowedRoles.Add(trimmed);
                                    model.AllKnownRoles.Add(trimmed);
                                }
                            }
                        }
                    }

                    if (allowedRoles.Count > 0)
                    {
                        model.PolicyAllowedRoles[policyName] = allowedRoles;
                    }
                }
                catch (Exception ex)
                {
                    logger?.Debug(
                        "[PrivilegeEscalationAndImpersonationPack] Failed reading AuthorizationPolicy '{PolicyName}': {Message}",
                        policyName,
                        ex.Message);
                }
            }
        }

        _ = securityOptions;
        return model;
    }

    private static void InspectAttributesForAuthorizationModel(
        object[] attributes,
        HashSet<string> referencedPolicies,
        AppAuthorizationModel model)
    {
        foreach (object attr in attributes)
        {
            if (attr is IAuthorizeData authData)
            {
                if (!string.IsNullOrWhiteSpace(authData.Policy))
                {
                    referencedPolicies.Add(authData.Policy.Trim());
                }

                if (!string.IsNullOrWhiteSpace(authData.Roles))
                {
                    foreach (string role in authData.Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!string.IsNullOrWhiteSpace(role))
                        {
                            model.AllKnownRoles.Add(role);
                        }
                    }
                }
            }

            if (TryExtractDisallowedRolesFromAttribute(attr, out List<string> disallowedRoles))
            {
                foreach (string role in disallowedRoles)
                {
                    model.AllDisallowedRoles.Add(role);
                    model.AllKnownRoles.Add(role);
                }
            }
        }
    }

    internal static bool TryExtractDisallowedRolesFromAttribute(object attr, out List<string> disallowedRoles)
    {
        disallowedRoles = [];
        Type attrType = attr.GetType();
        string shortName = StripAttributeAndGenericSuffix(attrType.Name);
        if (!shortName.Contains("DisallowRole", StringComparison.OrdinalIgnoreCase)
            && !shortName.Contains("DenyRole", StringComparison.OrdinalIgnoreCase)
            && !shortName.Contains("ForbidRole", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Check public/non-public properties and fields (including C# primary constructor captured fields like <roles>P).
        foreach (PropertyInfo prop in attrType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (prop.PropertyType == typeof(string) && prop.GetValue(attr) is string single && !string.IsNullOrWhiteSpace(single))
            {
                AddRoleTokens(disallowedRoles, single);
            }
            else if (typeof(IEnumerable<string>).IsAssignableFrom(prop.PropertyType)
                && prop.GetValue(attr) is IEnumerable<string> many)
            {
                foreach (string item in many)
                {
                    AddRoleTokens(disallowedRoles, item);
                }
            }
        }

        foreach (FieldInfo field in attrType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.FieldType == typeof(string) && field.GetValue(attr) is string single && !string.IsNullOrWhiteSpace(single))
            {
                AddRoleTokens(disallowedRoles, single);
            }
            else if (typeof(IEnumerable<string>).IsAssignableFrom(field.FieldType)
                && field.GetValue(attr) is IEnumerable<string> many)
            {
                foreach (string item in many)
                {
                    AddRoleTokens(disallowedRoles, item);
                }
            }
        }

        return disallowedRoles.Count > 0;
    }

    private static void AddRoleTokens(List<string> destination, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part)
                && !destination.Contains(part, StringComparer.OrdinalIgnoreCase))
            {
                destination.Add(part);
            }
        }
    }

    internal static bool HasUserIdRouteOrQueryParameter(MApiSecurityEndpointNode endpoint)
    {
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (string.Equals(param.Name, "userId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(param.Name, "targetUserId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(param.Name, "ownerId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(param.Name, "ownerUserId", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        return route.Contains("{userId", StringComparison.OrdinalIgnoreCase)
            || route.Contains("{targetUserId", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPlainScalarBoolOrStringJson(
        string? responseBody,
        IMLog<PrivilegeEscalationAndImpersonationPack>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            return doc.RootElement.ValueKind is JsonValueKind.True
                or JsonValueKind.False
                or JsonValueKind.String;
        }
        catch (JsonException ex)
        {
            // Non-JSON plain text response (e.g. bare "true"/"false" or plain text body); log at debug and check bool literals.
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Response body is not JSON when checking scalar read: {Message}",
                ex.Message);
            return trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool IsCallerOwnReadOnlySql(
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        SecurityEntityOwnershipResolver ownershipResolver,
        HashSet<string>? callerTokens)
    {
        if (statements is null || statements.Count == 0 || callerTokens is null || callerTokens.Count == 0)
        {
            return false;
        }

        string primaryCallerToken = callerTokens.FirstOrDefault(static t => long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            ?? callerTokens.FirstOrDefault(static t => Guid.TryParse(t, out _))
            ?? callerTokens.First();

        HashSet<string> queriedDomainUserOwnedTables = new(StringComparer.OrdinalIgnoreCase);
        bool queriedAnyNonUserOwnedDomainTable = false;

        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            string? cmdText = stmt.CommandText;
            if (!string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(cmdText))
            {
                continue;
            }

            foreach (TableUserOwnershipInfo mapped in ownershipResolver.GetAllMappedTables())
            {
                if (mapped.IsUserTable || mapped.IsRbacTable)
                {
                    continue;
                }

                if (!cmdText.Contains(mapped.TableName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (mapped.HasUserOwnershipPath && mapped.UserOwnershipHopCount >= 1)
                {
                    queriedDomainUserOwnedTables.Add(mapped.TableName);
                }
                else
                {
                    queriedAnyNonUserOwnedDomainTable = true;
                }
            }
        }

        // Only treat a GET as caller-own-data-only when it queried at least one domain user-owned table
        // (hop >= 1, NOT AspNetUsers auth lookups), queried NO unowned/server-wide/membership tables, and
        // exclusively filtered every queried user-owned table to the caller's own identity without OR.
        if (queriedDomainUserOwnedTables.Count == 0 || queriedAnyNonUserOwnedDomainTable)
        {
            return false;
        }

        foreach (string tableName in queriedDomainUserOwnedTables)
        {
            if (!ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                tableName,
                statements,
                primaryCallerToken,
                callerTokens))
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyDictionary<string, object>? TryGetSharedMembershipPks(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(SharedMembershipPksPropertyKey, out object? raw)
            && raw is IReadOnlyDictionary<string, object> dict
            && dict.Count > 0)
        {
            return dict;
        }

        return null;
    }

    private async Task<ResolvedModelRolePersona?> TryResolveOrSynthesizeRolePersonaAsync(
        ModelRolePersonaSpec spec,
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions effectiveSeedOptions,
        IReadOnlyDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> personaRoleIds,
        DiscoveredIdentityCatalog catalog,
        SecurityEntityOwnershipResolver ownershipResolver,
        Dictionary<SecurityPersonaDescriptor, SecurityAuthEnvelope?> cachedAuthEnvelopes,
        Dictionary<string, ResolvedModelRolePersona?> synthesizedCache,
        CancellationToken cancellationToken)
    {
        if (spec.TargetRoles.Count == 0)
        {
            return null;
        }

        if (synthesizedCache.TryGetValue(spec.CacheKey, out ResolvedModelRolePersona? cached))
        {
            return cached;
        }

        HashSet<string> targetRoleSet = new(spec.TargetRoles, StringComparer.OrdinalIgnoreCase);

        // Channel 1: Check whether InsufficientPermissionOrRole ALREADY satisfies the role condition
        // (i.e. lacks ALL required roles for LackingRoles mode, or holds a disallowed role for HoldingDisallowedRoles mode).
        SecurityAuthEnvelope? lowPrivEnvelope = await GetCachedPersonaEnvelopeAsync(
            SecurityPersonaDescriptor.InsufficientPermissionOrRole,
            endpoint,
            context,
            cachedAuthEnvelopes,
            cancellationToken).ConfigureAwait(false);

        if (lowPrivEnvelope is { IsSupported: true })
        {
            HashSet<string> lowPrivRoles = CollectEffectiveRolesForPersona(
                SecurityPersonaDescriptor.InsufficientPermissionOrRole,
                lowPrivEnvelope,
                effectiveSeedOptions,
                personaRoleIds,
                catalog,
                ResolvePrivilegeUserId(SecurityPersonaDescriptor.InsufficientPermissionOrRole, context));

            if (spec.Mode == ModelRolePersonaMode.LackingRoles)
            {
                bool holdsAnyTarget = SharesAnyValue(lowPrivRoles, targetRoleSet);
                if (!holdsAnyTarget && (lowPrivRoles.Count > 0 || context.AuthAdapter is PersonaTokenMinter))
                {
                    ResolvedModelRolePersona existing = new(
                        UseExistingPersona: true,
                        ExistingPersona: SecurityPersonaDescriptor.InsufficientPermissionOrRole,
                        SynthesizedBearerToken: null,
                        SynthesizedUserId: lowPrivEnvelope.SubjectUserId,
                        SynthesizedUserName: null,
                        DisplayLabel: SecurityPersonaDescriptor.InsufficientPermissionOrRole.ToString(),
                        ProofSource: "ExistingLowPrivilegePersonaLacksRole",
                        ProofDetail: $"LackedRoles=[{string.Join(",", spec.TargetRoles)}]; PersonaRoles=[{string.Join(",", lowPrivRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
                    synthesizedCache[spec.CacheKey] = existing;
                    return existing;
                }
            }
            else if (spec.Mode == ModelRolePersonaMode.HoldingDisallowedRoles
                && SharesAnyValue(lowPrivRoles, targetRoleSet))
            {
                ResolvedModelRolePersona existing = new(
                    UseExistingPersona: true,
                    ExistingPersona: SecurityPersonaDescriptor.InsufficientPermissionOrRole,
                    SynthesizedBearerToken: null,
                    SynthesizedUserId: lowPrivEnvelope.SubjectUserId,
                    SynthesizedUserName: null,
                    DisplayLabel: SecurityPersonaDescriptor.InsufficientPermissionOrRole.ToString(),
                    ProofSource: "ExistingLowPrivilegePersonaHoldsDisallowedRole",
                    ProofDetail: $"DisallowedRoles=[{string.Join(",", spec.TargetRoles)}]; PersonaRoles=[{string.Join(",", lowPrivRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
                synthesizedCache[spec.CacheKey] = existing;
                return existing;
            }
        }

        // Channel 2: Check IntraTenantNonOwner when LackingRoles (e.g. if InsufficientPermissionOrRole is unsupported
        // or holds the role, while IntraTenantNonOwner lacks it).
        SecurityAuthEnvelope? intraEnvelope = await GetCachedPersonaEnvelopeAsync(
            SecurityPersonaDescriptor.IntraTenantNonOwner,
            endpoint,
            context,
            cachedAuthEnvelopes,
            cancellationToken).ConfigureAwait(false);

        if (intraEnvelope is { IsSupported: true })
        {
            HashSet<string> intraRoles = CollectEffectiveRolesForPersona(
                SecurityPersonaDescriptor.IntraTenantNonOwner,
                intraEnvelope,
                effectiveSeedOptions,
                personaRoleIds,
                catalog,
                ResolvePrivilegeUserId(SecurityPersonaDescriptor.IntraTenantNonOwner, context));

            if (spec.Mode == ModelRolePersonaMode.LackingRoles
                && intraRoles.Count > 0
                && !SharesAnyValue(intraRoles, targetRoleSet))
            {
                ResolvedModelRolePersona existing = new(
                    UseExistingPersona: true,
                    ExistingPersona: SecurityPersonaDescriptor.IntraTenantNonOwner,
                    SynthesizedBearerToken: null,
                    SynthesizedUserId: intraEnvelope.SubjectUserId,
                    SynthesizedUserName: null,
                    DisplayLabel: SecurityPersonaDescriptor.IntraTenantNonOwner.ToString(),
                    ProofSource: "ExistingIntraTenantPersonaLacksRole",
                    ProofDetail: $"LackedRoles=[{string.Join(",", spec.TargetRoles)}]; PersonaRoles=[{string.Join(",", intraRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
                synthesizedCache[spec.CacheKey] = existing;
                return existing;
            }
        }

        // Channel 3: Synthesize a real disposable DB user + signed JWT using the app's live JwtBearerOptions!
        ResolvedModelRolePersona? synthesized = await TrySynthesizeModelRolePersonaAsync(
            spec,
            targetRoleSet,
            lowPrivEnvelope ?? intraEnvelope,
            context,
            effectiveSeedOptions,
            catalog,
            ownershipResolver,
            cancellationToken).ConfigureAwait(false);

        synthesizedCache[spec.CacheKey] = synthesized;
        return synthesized;
    }

    private HashSet<string> CollectEffectiveRolesForPersona(
        SecurityPersonaDescriptor persona,
        SecurityAuthEnvelope? envelope,
        EnterpriseSecurityAuditOptions effectiveSeedOptions,
        IReadOnlyDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> personaRoleIds,
        DiscoveredIdentityCatalog catalog,
        string fallbackUserId)
    {
        HashSet<string> roles = new(StringComparer.OrdinalIgnoreCase);

        string? rawToken = ExtractBearerTokenFromEnvelope(envelope);
        if (!string.IsNullOrWhiteSpace(rawToken))
        {
            ExtractJwtPrivileges(rawToken, effectiveSeedOptions, out HashSet<string> jwtRoles, out _, out _);
            roles.UnionWith(jwtRoles);
        }

        if (personaRoleIds.TryGetValue(persona, out IReadOnlyList<string>? declaredRoles))
        {
            HashSet<string> roleIds = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> roleNames = new(StringComparer.OrdinalIgnoreCase);
            ResolveRoleTokensFromCatalog(declaredRoles, catalog, roleIds, roleNames, out _);
            roles.UnionWith(roleNames);
            roles.UnionWith(roleIds);
        }

        HashSet<string> dbRoleIds = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> dbRoleNames = new(StringComparer.OrdinalIgnoreCase);
        CollectDbRolesForIdentity(ExtractIdentityKeys(envelope, fallbackUserId), catalog, dbRoleIds, dbRoleNames, out _);
        roles.UnionWith(dbRoleNames);
        roles.UnionWith(dbRoleIds);

        return roles;
    }

    private async Task<ResolvedModelRolePersona?> TrySynthesizeModelRolePersonaAsync(
        ModelRolePersonaSpec spec,
        HashSet<string> targetRoleSet,
        SecurityAuthEnvelope? templateEnvelope,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions effectiveSeedOptions,
        DiscoveredIdentityCatalog catalog,
        SecurityEntityOwnershipResolver ownershipResolver,
        CancellationToken cancellationToken)
    {
        string? templateRawJwt = ExtractBearerTokenFromEnvelope(templateEnvelope);
        LiveJwtSigningConfig? signingConfig = await TryResolveLiveJwtSigningConfigAsync(
            context.HostContext.Services,
            templateRawJwt,
            cancellationToken).ConfigureAwait(false);

        if (signingConfig is null)
        {
            return null;
        }

        // Learn baseline roles from template JWT (minus target excluded roles, or plus target disallowed roles).
        HashSet<string> desiredRoles = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(templateRawJwt))
        {
            ExtractJwtPrivileges(templateRawJwt, effectiveSeedOptions, out HashSet<string> templateRoles, out _, out _);
            foreach (string r in templateRoles)
            {
                if (spec.Mode == ModelRolePersonaMode.LackingRoles && targetRoleSet.Contains(r))
                {
                    continue;
                }

                desiredRoles.Add(r);
            }
        }

        if (spec.Mode == ModelRolePersonaMode.HoldingDisallowedRoles)
        {
            foreach (string disallowed in spec.TargetRoles)
            {
                desiredRoles.Add(disallowed);
            }
        }

        // Keep at least one non-privileged base role if the template had only the excluded role (e.g. "Login" if in DB).
        if (desiredRoles.Count == 0)
        {
            foreach (HashSet<string> names in catalog.RoleIdToNames.Values)
            {
                foreach (string name in names)
                {
                    if (string.Equals(name, "Login", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "User", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "Member", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!targetRoleSet.Contains(name))
                        {
                            desiredRoles.Add(name);
                        }
                    }
                }
            }
        }

        string? synthUserId = null;
        string? synthUserName = null;
        CreatedSyntheticRoleUserCleanup? cleanup = null;

        // Provision a real disposable DB user row + user-role links + shared membership link inside SQL suppression
        // so both JWT role claims AND DB-backed role/user/object-access checks succeed seamlessly.
        // Every created row is tracked and deleted in ExecuteAsync's finally block (same cleanup contract as seed).
        using (ScopedEfSqlAuditListener.BeginSuppression())
        {
            (synthUserId, synthUserName, cleanup) = await TryProvisionSyntheticRoleUserInDbAsync(
                context.HostContext.Services,
                ownershipResolver,
                catalog,
                context.HostContext,
                templateEnvelope,
                desiredRoles,
                targetRoleSet,
                spec.Mode,
                cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(synthUserId))
        {
            // Fall back to template subject identity with modified role claims only if no EF user table exists.
            synthUserId = templateEnvelope?.SubjectUserId ?? $"synth-role-{Guid.NewGuid():N}";
        }

        synthUserName ??= $"model-role-{Guid.NewGuid():N}"[..20];

        string? mintedJwt = TryMintRoleAdjustedJwt(
            signingConfig,
            templateRawJwt,
            synthUserId,
            synthUserName,
            desiredRoles,
            context.TenantAId,
            effectiveSeedOptions);

        if (string.IsNullOrWhiteSpace(mintedJwt))
        {
            return null;
        }

        string detail = spec.Mode == ModelRolePersonaMode.LackingRoles
            ? $"LackedRoles=[{string.Join(",", spec.TargetRoles)}]; AssignedRoles=[{string.Join(",", desiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; SynthUserId={synthUserId}"
            : $"HeldDisallowedRoles=[{string.Join(",", spec.TargetRoles)}]; AssignedRoles=[{string.Join(",", desiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; SynthUserId={synthUserId}";

        return new ResolvedModelRolePersona(
            UseExistingPersona: false,
            ExistingPersona: SecurityPersonaDescriptor.InsufficientPermissionOrRole,
            SynthesizedBearerToken: mintedJwt,
            SynthesizedUserId: synthUserId,
            SynthesizedUserName: synthUserName,
            DisplayLabel: spec.DisplayLabel,
            ProofSource: "ModelSynthesizedRolePersona",
            ProofDetail: detail,
            Cleanup: cleanup);
    }

    private async Task<LiveJwtSigningConfig?> TryResolveLiveJwtSigningConfigAsync(
        IServiceProvider hostServices,
        string? templateRawJwt,
        CancellationToken cancellationToken)
    {
        IOptionsMonitor<JwtBearerOptions>? jwtMonitor = hostServices.GetService<IOptionsMonitor<JwtBearerOptions>>();
        IAuthenticationSchemeProvider? schemeProvider = hostServices.GetService<IAuthenticationSchemeProvider>();

        List<string> schemeNames = [];
        if (schemeProvider is not null)
        {
            try
            {
                IEnumerable<AuthenticationScheme> schemes = await schemeProvider.GetAllSchemesAsync().ConfigureAwait(false);
                foreach (AuthenticationScheme scheme in schemes)
                {
                    if (!string.IsNullOrWhiteSpace(scheme.Name)
                        && !schemeNames.Contains(scheme.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        schemeNames.Add(scheme.Name);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[PrivilegeEscalationAndImpersonationPack] Failed enumerating auth schemes for model role persona: {Message}",
                    ex.Message);
            }
        }

        if (!schemeNames.Contains(JwtBearerDefaults.AuthenticationScheme, StringComparer.OrdinalIgnoreCase))
        {
            schemeNames.Add(JwtBearerDefaults.AuthenticationScheme);
        }

        if (!schemeNames.Contains(Microsoft.Extensions.Options.Options.DefaultName, StringComparer.OrdinalIgnoreCase))
        {
            schemeNames.Add(Microsoft.Extensions.Options.Options.DefaultName);
        }

        string? preferredAlg = TryReadJwtHeaderAlgorithm(templateRawJwt, _logger);

        if (jwtMonitor is not null)
        {
            foreach (string schemeName in schemeNames)
            {
                try
                {
                    JwtBearerOptions bearer = jwtMonitor.Get(schemeName);
                    TokenValidationParameters? tvp = bearer?.TokenValidationParameters;
                    if (tvp is null)
                    {
                        continue;
                    }

                    SecurityKey? key = tvp.IssuerSigningKey ?? tvp.IssuerSigningKeys?.FirstOrDefault();
                    if (key is null)
                    {
                        continue;
                    }

                    if (key is SymmetricSecurityKey symKey)
                    {
                        string alg = ResolveHmacAlgorithm(preferredAlg, symKey.KeySize);
                        string? issuer = tvp.ValidIssuer ?? tvp.ValidIssuers?.FirstOrDefault();
                        string? audience = tvp.ValidAudience ?? tvp.ValidAudiences?.FirstOrDefault();
                        return new LiveJwtSigningConfig(
                            Credentials: new SigningCredentials(symKey, alg),
                            Algorithm: alg,
                            Issuer: issuer,
                            Audience: audience,
                            NameClaimType: string.IsNullOrWhiteSpace(tvp.NameClaimType) ? ClaimTypes.Name : tvp.NameClaimType,
                            RoleClaimType: string.IsNullOrWhiteSpace(tvp.RoleClaimType) ? ClaimTypes.Role : tvp.RoleClaimType);
                    }

                    if (key is RsaSecurityKey rsaKey && rsaKey.PrivateKeyStatus != PrivateKeyStatus.DoesNotExist)
                    {
                        string? issuer = tvp.ValidIssuer ?? tvp.ValidIssuers?.FirstOrDefault();
                        string? audience = tvp.ValidAudience ?? tvp.ValidAudiences?.FirstOrDefault();
                        return new LiveJwtSigningConfig(
                            Credentials: new SigningCredentials(rsaKey, SecurityAlgorithms.RsaSha256),
                            Algorithm: SecurityAlgorithms.RsaSha256,
                            Issuer: issuer,
                            Audience: audience,
                            NameClaimType: string.IsNullOrWhiteSpace(tvp.NameClaimType) ? ClaimTypes.Name : tvp.NameClaimType,
                            RoleClaimType: string.IsNullOrWhiteSpace(tvp.RoleClaimType) ? ClaimTypes.Role : tvp.RoleClaimType);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Debug(
                        "[PrivilegeEscalationAndImpersonationPack] Could not inspect JwtBearerOptions for scheme '{Scheme}': {Message}",
                        schemeName,
                        ex.Message);
                }
            }
        }

        IRsaKeyStore? rsaKeyStore = hostServices.GetService<IRsaKeyStore>();
        if (rsaKeyStore is not null)
        {
            SigningCredentials creds = rsaKeyStore.GetCurrentSigningCredentials();
            return new LiveJwtSigningConfig(
                Credentials: creds,
                Algorithm: creds.Algorithm,
                Issuer: null,
                Audience: null,
                NameClaimType: ClaimTypes.Name,
                RoleClaimType: ClaimTypes.Role);
        }

        return null;
    }

    private static string? TryReadJwtHeaderAlgorithm(
        string? rawJwt,
        IMLog<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        if (string.IsNullOrWhiteSpace(rawJwt))
        {
            return null;
        }

        try
        {
            JwtSecurityTokenHandler handler = new();
            if (handler.CanReadToken(rawJwt))
            {
                JwtSecurityToken token = handler.ReadJwtToken(rawJwt);
                return token.Header.Alg;
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not inspect template JWT header algorithm: {Message}",
                ex.Message);
            return null;
        }

        return null;
    }

    private static string ResolveHmacAlgorithm(string? preferredAlg, int keySizeBits)
    {
        if (string.Equals(preferredAlg, SecurityAlgorithms.HmacSha512, StringComparison.OrdinalIgnoreCase)
            || string.Equals(preferredAlg, SecurityAlgorithms.HmacSha512Signature, StringComparison.OrdinalIgnoreCase))
        {
            return keySizeBits >= 512 ? SecurityAlgorithms.HmacSha512Signature : SecurityAlgorithms.HmacSha256;
        }

        if (string.Equals(preferredAlg, SecurityAlgorithms.HmacSha384, StringComparison.OrdinalIgnoreCase)
            || string.Equals(preferredAlg, SecurityAlgorithms.HmacSha384Signature, StringComparison.OrdinalIgnoreCase))
        {
            return keySizeBits >= 384 ? SecurityAlgorithms.HmacSha384 : SecurityAlgorithms.HmacSha256;
        }

        return SecurityAlgorithms.HmacSha256;
    }

    private async Task<(string? UserId, string? UserName, CreatedSyntheticRoleUserCleanup? Cleanup)> TryProvisionSyntheticRoleUserInDbAsync(
        IServiceProvider hostServices,
        SecurityEntityOwnershipResolver ownershipResolver,
        DiscoveredIdentityCatalog catalog,
        ISecurityTestHostContext hostContext,
        SecurityAuthEnvelope? templateEnvelope,
        HashSet<string> desiredRoles,
        HashSet<string> targetRoleSet,
        ModelRolePersonaMode mode,
        CancellationToken cancellationToken)
    {
        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return (null, null, null);
        }

        IReadOnlyList<TableUserOwnershipInfo> userTables = ownershipResolver.GetAllMappedTables()
            .Where(static t => t.IsUserTable && t.PrimaryKeyColumns.Count == 1)
            .ToList();

        if (userTables.Count == 0)
        {
            return (null, null, null);
        }

        TableUserOwnershipInfo primaryUserTable = userTables[0];
        using IServiceScope scope = scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService(primaryUserTable.DbContextType) is not DbContext db)
        {
            return (null, null, null);
        }

        IEntityType? userEntityType = db.Model.GetEntityTypes().FirstOrDefault(e =>
            !e.IsOwned()
            && !e.HasSharedClrType
            && !e.ClrType.IsAbstract
            && string.Equals(
                SecurityEntityOwnershipResolver.NormalizeIdentifier(e.GetTableName() ?? string.Empty),
                primaryUserTable.NormalizedTableName,
                StringComparison.OrdinalIgnoreCase));

        if (userEntityType is null)
        {
            return (null, null, null);
        }

        IKey? userPk = userEntityType.FindPrimaryKey();
        if (userPk is null || userPk.Properties.Count != 1)
        {
            return (null, null, null);
        }

        // First try to clone an existing non-owner user row (template user if present in DB, else any non-first user).
        string uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
        string synthUserName = $"secrole_{uniqueSuffix}";
        string synthEmail = $"{synthUserName}@audit.local";

        object? templateUser = null;
        try
        {
            string? templateId = templateEnvelope?.SubjectUserId;
            if (!string.IsNullOrWhiteSpace(templateId))
            {
                object? coerced = CoerceKeyValueForProperty(templateId, userPk.Properties[0].ClrType);
                if (coerced is not null)
                {
                    templateUser = await db.FindAsync(userEntityType.ClrType, [coerced], cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not load template user row for role persona cloning: {Message}",
                ex.Message);
        }

        object? clonedUser;
        try
        {
            ConstructorInfo? ctor = userEntityType.ClrType.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                Type.EmptyTypes);
            clonedUser = ctor is not null
                ? ctor.Invoke(null)
                : RuntimeHelpers.GetUninitializedObject(userEntityType.ClrType);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not instantiate user entity '{Entity}': {Message}",
                userEntityType.ClrType.Name,
                ex.Message);
            return (null, null, null);
        }

        IProperty pkProp = userPk.Properties[0];
        foreach (IProperty prop in userEntityType.GetProperties())
        {
            PropertyInfo? clrProp = prop.PropertyInfo;
            if (clrProp is null || !clrProp.CanWrite || clrProp.GetIndexParameters().Length > 0)
            {
                continue;
            }

            Type targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            bool isPk = string.Equals(prop.Name, pkProp.Name, StringComparison.OrdinalIgnoreCase);
            if (isPk)
            {
                if (prop.ValueGenerated == ValueGenerated.OnAdd && (targetType == typeof(int) || targetType == typeof(long)))
                {
                    continue;
                }

                if (targetType == typeof(Guid))
                {
                    clrProp.SetValue(clonedUser, Guid.NewGuid());
                }
                else if (targetType == typeof(string))
                {
                    clrProp.SetValue(clonedUser, Guid.NewGuid().ToString("D"));
                }

                continue;
            }

            // Copy non-unique scalar properties from template user when available, while refreshing unique identity fields.
            if (string.Equals(prop.Name, "UserName", StringComparison.OrdinalIgnoreCase))
            {
                clrProp.SetValue(clonedUser, synthUserName);
                continue;
            }

            if (string.Equals(prop.Name, "NormalizedUserName", StringComparison.OrdinalIgnoreCase))
            {
                clrProp.SetValue(clonedUser, synthUserName.ToUpperInvariant());
                continue;
            }

            if (string.Equals(prop.Name, "Email", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "EmailAddress", StringComparison.OrdinalIgnoreCase))
            {
                clrProp.SetValue(clonedUser, synthEmail);
                continue;
            }

            if (string.Equals(prop.Name, "NormalizedEmail", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "NormalizedEmailAddress", StringComparison.OrdinalIgnoreCase))
            {
                clrProp.SetValue(clonedUser, synthEmail.ToUpperInvariant());
                continue;
            }

            if (string.Equals(prop.Name, "SecurityStamp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "ConcurrencyStamp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, "ApiKey", StringComparison.OrdinalIgnoreCase))
            {
                if (targetType == typeof(string))
                {
                    clrProp.SetValue(clonedUser, Guid.NewGuid().ToString("N"));
                }

                continue;
            }

            if (templateUser is not null && clrProp.CanRead)
            {
                try
                {
                    object? templateVal = clrProp.GetValue(templateUser);
                    if (templateVal is not null && !prop.IsUniqueIndex())
                    {
                        clrProp.SetValue(clonedUser, templateVal);
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Debug(
                        "[PrivilegeEscalationAndImpersonationPack] Could not copy property '{Prop}' from template user: {Message}",
                        prop.Name,
                        ex.Message);
                }
            }

            if (!prop.IsNullable || prop.IsUniqueIndex())
            {
                if (targetType == typeof(string))
                {
                    clrProp.SetValue(clonedUser, $"{prop.Name.ToLowerInvariant()}_{uniqueSuffix}");
                }
                else if (targetType == typeof(Guid))
                {
                    clrProp.SetValue(clonedUser, Guid.NewGuid());
                }
                else if (targetType == typeof(DateTime))
                {
                    clrProp.SetValue(clonedUser, DateTime.UtcNow);
                }
                else if (targetType == typeof(DateTimeOffset))
                {
                    clrProp.SetValue(clonedUser, DateTimeOffset.UtcNow);
                }
                else if (targetType == typeof(bool))
                {
                    clrProp.SetValue(clonedUser, false);
                }
            }
        }

        string? createdUserId;
        try
        {
            db.ChangeTracker.Clear();
            db.Add(clonedUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            object? pkVal = pkProp.PropertyInfo?.GetValue(clonedUser);
            createdUserId = pkVal?.ToString();
            db.ChangeTracker.Clear();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not persist synthetic role persona user in '{Table}': {Message}",
                primaryUserTable.TableName,
                ex.Message);
            return (null, null, null);
        }

        if (string.IsNullOrWhiteSpace(createdUserId))
        {
            return (null, null, null);
        }

        List<(string? SchemaName, string TableName, string UserFkColumn)> createdJoinTables = [];

        // Link desired roles in the discovered user-role join table (if present) so DB-backed role checks match JWT claims.
        (string? roleJoinSchema, string? roleJoinTable, string? roleJoinUserFk) = await TryAssignRolesToSyntheticUserAsync(
            db,
            userEntityType,
            createdUserId,
            desiredRoles,
            targetRoleSet,
            mode,
            catalog,
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(roleJoinTable) && !string.IsNullOrWhiteSpace(roleJoinUserFk))
        {
            createdJoinTables.Add((roleJoinSchema, roleJoinTable, roleJoinUserFk));
        }

        // Link the synthetic role persona to the shared membership root (if any) so object-access filters
        // on shared resources do not mask a missing role policy.
        IReadOnlyDictionary<string, object>? sharedPks = TryGetSharedMembershipPks(hostContext);
        if (sharedPks is not null)
        {
            foreach (MembershipJoinInfo join in ownershipResolver.GetAllMembershipJoins())
            {
                if (join.DbContextType == primaryUserTable.DbContextType
                    && sharedPks.TryGetValue(join.NormalizedResourceTableName, out object? sharedRootPk))
                {
                    await TryInsertJoinPairRawSqlAsync(
                        db,
                        join.JoinSchemaName,
                        join.JoinTableName,
                        join.UserFkColumn,
                        join.ResourceFkColumn,
                        createdUserId,
                        sharedRootPk,
                        cancellationToken).ConfigureAwait(false);
                    createdJoinTables.Add((join.JoinSchemaName, join.JoinTableName, join.UserFkColumn));
                }
            }
        }

        StoreObjectIdentifier userStoreId = StoreObjectIdentifier.Table(primaryUserTable.TableName, userEntityType.GetSchema());
        string userPkCol = pkProp.GetColumnName(userStoreId) ?? pkProp.Name;
        CreatedSyntheticRoleUserCleanup cleanupRecord = new(
            DbContextType: primaryUserTable.DbContextType,
            UserSchemaName: userEntityType.GetSchema(),
            UserTableName: primaryUserTable.TableName,
            UserPkColumn: userPkCol,
            UserPkValue: createdUserId,
            JoinTables: createdJoinTables);

        return (createdUserId, synthUserName, cleanupRecord);
    }

    private async Task CleanupSyntheticRoleUsersAsync(
        IServiceProvider hostServices,
        IReadOnlyCollection<ResolvedModelRolePersona?> synthesizedPersonas)
    {
        List<CreatedSyntheticRoleUserCleanup> cleanups = [];
        foreach (ResolvedModelRolePersona? persona in synthesizedPersonas)
        {
            if (persona?.Cleanup is { } cleanup)
            {
                cleanups.Add(cleanup);
            }
        }

        if (cleanups.Count == 0)
        {
            return;
        }

        IServiceScopeFactory? scopeFactory = hostServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return;
        }

        using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();

        foreach (IGrouping<Type, CreatedSyntheticRoleUserCleanup> group in cleanups.GroupBy(static c => c.DbContextType))
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(group.Key) is not DbContext db)
                {
                    continue;
                }

                DbConnection conn = db.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(CancellationToken.None).ConfigureAwait(false);
                }

                try
                {
                    string connType = conn.GetType().Name;
                    bool isSqlServer = connType.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase)
                        && !connType.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
                        && !connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);
                    bool isMySql = connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);

                    string Quote(string ident) => isSqlServer
                        ? $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]"
                        : isMySql
                            ? $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`"
                            : $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

                    foreach (CreatedSyntheticRoleUserCleanup item in group)
                    {
                        object pkParamVal = CoerceScalarForRawSql(item.UserPkValue);
                        foreach ((string? jSchema, string jTable, string jUserFk) in item.JoinTables)
                        {
                            string qualifiedJoin = string.IsNullOrWhiteSpace(jSchema)
                                ? Quote(jTable)
                                : $"{Quote(jSchema)}.{Quote(jTable)}";
                            using DbCommand delJoin = conn.CreateCommand();
                            delJoin.CommandText = $"DELETE FROM {qualifiedJoin} WHERE {Quote(jUserFk)} = @u";
                            DbParameter pJ = delJoin.CreateParameter();
                            pJ.ParameterName = "@u";
                            pJ.Value = pkParamVal;
                            delJoin.Parameters.Add(pJ);
                            _ = await delJoin.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                        }

                        string qualifiedUser = string.IsNullOrWhiteSpace(item.UserSchemaName)
                            ? Quote(item.UserTableName)
                            : $"{Quote(item.UserSchemaName)}.{Quote(item.UserTableName)}";
                        using DbCommand delUser = conn.CreateCommand();
                        delUser.CommandText = $"DELETE FROM {qualifiedUser} WHERE {Quote(item.UserPkColumn)} = @u";
                        DbParameter pU = delUser.CreateParameter();
                        pU.ParameterName = "@u";
                        pU.Value = pkParamVal;
                        delUser.Parameters.Add(pU);
                        _ = await delUser.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[PrivilegeEscalationAndImpersonationPack] Could not clean up synthetic role persona rows in '{DbContext}': {Message}",
                    group.Key.Name,
                    ex.Message);
            }
        }
    }

    private async Task<(string? SchemaName, string? TableName, string? UserFkColumn)> TryAssignRolesToSyntheticUserAsync(
        DbContext db,
        IEntityType userEntityType,
        string createdUserId,
        HashSet<string> desiredRoles,
        HashSet<string> targetRoleSet,
        ModelRolePersonaMode mode,
        DiscoveredIdentityCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (desiredRoles.Count == 0)
        {
            return (null, null, null);
        }

        // Resolve desired role names -> DB role IDs via discovered catalog.
        List<string> roleIdsToAssign = [];
        foreach ((string roleId, HashSet<string> names) in catalog.RoleIdToNames)
        {
            bool matchesDesired = names.Any(n => desiredRoles.Contains(n)) || desiredRoles.Contains(roleId);
            bool matchesExcluded = mode == ModelRolePersonaMode.LackingRoles
                && (names.Any(n => targetRoleSet.Contains(n)) || targetRoleSet.Contains(roleId));
            if (matchesDesired && !matchesExcluded)
            {
                roleIdsToAssign.Add(roleId);
            }
        }

        if (roleIdsToAssign.Count == 0)
        {
            return (null, null, null);
        }

        // Find the EF join entity linking userEntityType + a role entity (2 FKs: one to user, one to role).
        foreach (IEntityType entity in db.Model.GetEntityTypes())
        {
            if (entity.IsOwned() || entity.HasSharedClrType || entity.ClrType.IsAbstract)
            {
                continue;
            }

            string? tableName = entity.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
            {
                continue;
            }

            StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
            string? userFkCol = null;
            string? roleFkCol = null;

            foreach (IForeignKey fk in entity.GetForeignKeys())
            {
                if (fk.Properties.Count != 1)
                {
                    continue;
                }

                string fkCol = fk.Properties[0].GetColumnName(storeId) ?? fk.Properties[0].Name;
                if (fk.PrincipalEntityType == userEntityType)
                {
                    userFkCol = fkCol;
                }
                else
                {
                    string principalName = fk.PrincipalEntityType.ClrType.Name;
                    string principalTable = fk.PrincipalEntityType.GetTableName() ?? string.Empty;
                    if (principalName.Contains("Role", StringComparison.OrdinalIgnoreCase)
                        || principalTable.Contains("Role", StringComparison.OrdinalIgnoreCase))
                    {
                        roleFkCol = fkCol;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(userFkCol) || string.IsNullOrWhiteSpace(roleFkCol))
            {
                continue;
            }

            foreach (string roleId in roleIdsToAssign)
            {
                await TryInsertJoinPairRawSqlAsync(
                    db,
                    entity.GetSchema(),
                    tableName,
                    userFkCol,
                    roleFkCol,
                    createdUserId,
                    roleId,
                    cancellationToken).ConfigureAwait(false);
            }

            return (entity.GetSchema(), tableName, userFkCol);
        }

        return (null, null, null);
    }

    private async Task TryInsertJoinPairRawSqlAsync(
        DbContext db,
        string? schemaName,
        string tableName,
        string leftCol,
        string rightCol,
        object leftVal,
        object rightVal,
        CancellationToken cancellationToken)
    {
        try
        {
            DbConnection conn = db.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere)
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                string connType = conn.GetType().Name;
                bool isSqlServer = connType.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase)
                    && !connType.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
                    && !connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);
                bool isMySql = connType.Contains("MySql", StringComparison.OrdinalIgnoreCase);

                string Quote(string ident) => isSqlServer
                    ? $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]"
                    : isMySql
                        ? $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`"
                        : $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

                string qualified = string.IsNullOrWhiteSpace(schemaName)
                    ? Quote(tableName)
                    : $"{Quote(schemaName)}.{Quote(tableName)}";

                using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = $"INSERT INTO {qualified} ({Quote(leftCol)}, {Quote(rightCol)}) VALUES (@l, @r)";

                DbParameter pL = cmd.CreateParameter();
                pL.ParameterName = "@l";
                pL.Value = CoerceScalarForRawSql(leftVal);
                cmd.Parameters.Add(pL);

                DbParameter pR = cmd.CreateParameter();
                pR.ParameterName = "@r";
                pR.Value = CoerceScalarForRawSql(rightVal);
                cmd.Parameters.Add(pR);

                _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (openedHere && conn.State == ConnectionState.Open)
                {
                    await conn.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not insert join row into '{Table}': {Message}",
                tableName,
                ex.Message);
        }
    }

    private static object CoerceScalarForRawSql(object value)
    {
        if (value is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num))
        {
            return num;
        }

        return value;
    }

    private static object? CoerceKeyValueForProperty(string raw, Type propertyType)
    {
        Type target = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (target == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i))
        {
            return i;
        }

        if (target == typeof(long) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
        {
            return l;
        }

        if (target == typeof(Guid) && Guid.TryParse(raw, out Guid g))
        {
            return g;
        }

        return target == typeof(string) ? raw : null;
    }

    private string? TryMintRoleAdjustedJwt(
        LiveJwtSigningConfig signingConfig,
        string? templateRawJwt,
        string userId,
        string userName,
        HashSet<string> assignedRoles,
        string tenantId,
        EnterpriseSecurityAuditOptions cfg)
    {
        try
        {
            List<Claim> claims = [];
            string? issuer = signingConfig.Issuer;
            string? audience = signingConfig.Audience;

            HashSet<string> strippedClaimTypes = new(StringComparer.OrdinalIgnoreCase)
            {
                JwtRegisteredClaimNames.Sub,
                JwtRegisteredClaimNames.NameId,
                ClaimTypes.NameIdentifier,
                JwtRegisteredClaimNames.UniqueName,
                JwtRegisteredClaimNames.Name,
                ClaimTypes.Name,
                "preferred_username",
                "username",
                JwtRegisteredClaimNames.Jti,
                JwtRegisteredClaimNames.Nbf,
                JwtRegisteredClaimNames.Exp,
                JwtRegisteredClaimNames.Iat,
                JwtRegisteredClaimNames.Iss,
                JwtRegisteredClaimNames.Aud,
                ClaimTypes.Role,
                "role",
                "roles",
                signingConfig.NameClaimType,
                signingConfig.RoleClaimType
            };

            if (!string.IsNullOrWhiteSpace(cfg.CustomRoleClaimType))
            {
                strippedClaimTypes.Add(cfg.CustomRoleClaimType.Trim());
            }

            if (!string.IsNullOrWhiteSpace(templateRawJwt))
            {
                JwtSecurityTokenHandler readHandler = new();
                if (readHandler.CanReadToken(templateRawJwt))
                {
                    JwtSecurityToken templateToken = readHandler.ReadJwtToken(templateRawJwt);
                    issuer ??= templateToken.Issuer;
                    audience ??= templateToken.Audiences.FirstOrDefault();

                    foreach (Claim c in templateToken.Claims)
                    {
                        if (!strippedClaimTypes.Contains(c.Type))
                        {
                            claims.Add(new Claim(c.Type, c.Value, c.ValueType));
                        }
                    }
                }
            }

            claims.Add(new Claim(JwtRegisteredClaimNames.NameId, userId));
            claims.Add(new Claim(JwtRegisteredClaimNames.Sub, userId));
            claims.Add(new Claim(JwtRegisteredClaimNames.Name, userName));
            claims.Add(new Claim(JwtRegisteredClaimNames.UniqueName, userName));
            if (!string.Equals(signingConfig.NameClaimType, JwtRegisteredClaimNames.Name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(signingConfig.NameClaimType, JwtRegisteredClaimNames.UniqueName, StringComparison.OrdinalIgnoreCase))
            {
                claims.Add(new Claim(signingConfig.NameClaimType, userName));
            }

            claims.Add(new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")));

            if (!string.IsNullOrWhiteSpace(tenantId)
                && !claims.Any(static c => string.Equals(c.Type, "tenant_id", StringComparison.OrdinalIgnoreCase)))
            {
                claims.Add(new Claim("tenant_id", tenantId));
            }

            foreach (string role in assignedRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
                if (!string.Equals(signingConfig.RoleClaimType, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase))
                {
                    claims.Add(new Claim(signingConfig.RoleClaimType, role));
                }
            }

            DateTime now = DateTime.UtcNow;
            SecurityTokenDescriptor descriptor = new()
            {
                Subject = new ClaimsIdentity(claims),
                Issuer = issuer,
                Audience = audience,
                NotBefore = now.AddMinutes(-1),
                Expires = now.AddHours(1),
                IssuedAt = now,
                SigningCredentials = signingConfig.Credentials
            };

            JwtSecurityTokenHandler writeHandler = new();
            SecurityToken token = writeHandler.CreateToken(descriptor);
            return writeHandler.WriteToken(token);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed minting model role persona JWT: {Message}",
                ex.Message);
            return null;
        }
    }
}
