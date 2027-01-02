namespace Muonroi.SecurityTesting.Enterprise.Auth;

/// <summary>
/// Runtime reflection bridge to optional <c>Muonroi.Auth.Jwt</c> host services
/// (<c>IRsaKeyStore</c> and <c>ITokenRevocationStore</c>).
/// <para>
/// GAP 118-1: Avoids a direct compile-time / NuGet dependency from
/// <c>Muonroi.SecurityTesting.Enterprise</c> onto <c>Muonroi.Auth</c> so installing the
/// scanner never lifts the target application's pinned <c>Muonroi.Auth</c> version while
/// remaining 100% compatible with whichever <c>Muonroi.Auth</c> version the host loaded.
/// </para>
/// </summary>
internal static class HostAuthServiceBridge
{
    private const string RsaKeyStoreFullName = "Muonroi.Auth.Jwt.IRsaKeyStore";
    private const string TokenRevocationStoreFullName = "Muonroi.Auth.Jwt.ITokenRevocationStore";

    internal static SigningCredentials? TryGetCurrentRsaSigningCredentials(
        IServiceProvider hostServices,
        ILogger? logger = null)
    {
        try
        {
            Type? rsaKeyStoreType = ResolveLoadedInterfaceType(RsaKeyStoreFullName);
            if (rsaKeyStoreType is null)
            {
                return null;
            }

            object? store = hostServices.GetService(rsaKeyStoreType);
            if (store is null)
            {
                return null;
            }

            MethodInfo? getCreds = rsaKeyStoreType.GetMethod("GetCurrentSigningCredentials", Type.EmptyTypes)
                ?? store.GetType().GetMethod("GetCurrentSigningCredentials", Type.EmptyTypes);
            return getCreds?.Invoke(store, null) as SigningCredentials;
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[HostAuthServiceBridge] Could not invoke IRsaKeyStore.GetCurrentSigningCredentials(): {Message}",
                ex.Message);
            return null;
        }
    }

    internal static bool TryRevokeAndVerifyToken(
        IServiceProvider hostServices,
        string jti,
        DateTime expiresUtc,
        ILogger? logger,
        out string? storeEvidence)
    {
        storeEvidence = null;
        if (string.IsNullOrWhiteSpace(jti))
        {
            return false;
        }

        try
        {
            Type? storeType = ResolveLoadedInterfaceType(TokenRevocationStoreFullName);
            if (storeType is null)
            {
                return false;
            }

            object? store = hostServices.GetService(storeType);
            if (store is null)
            {
                return false;
            }

            MethodInfo? revokeMethod = storeType.GetMethod("Revoke", [typeof(string), typeof(DateTime)])
                ?? store.GetType().GetMethod("Revoke", [typeof(string), typeof(DateTime)]);
            MethodInfo? isRevokedMethod = storeType.GetMethod("IsRevoked", [typeof(string)])
                ?? store.GetType().GetMethod("IsRevoked", [typeof(string)]);

            if (revokeMethod is null || isRevokedMethod is null)
            {
                return false;
            }

            revokeMethod.Invoke(store, [jti, expiresUtc]);
            if (isRevokedMethod.Invoke(store, [jti]) is true)
            {
                storeEvidence = $"{store.GetType().Name}.IsRevoked({jti})=True";
                return true;
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[HostAuthServiceBridge] Could not register revoked JTI '{Jti}' in host ITokenRevocationStore: {Message}",
                jti,
                ex.Message);
        }

        return false;
    }

    internal static bool TryIsTokenRevoked(
        IServiceProvider hostServices,
        string jti,
        ILogger? logger,
        out string? storeTypeName)
    {
        storeTypeName = null;
        if (string.IsNullOrWhiteSpace(jti))
        {
            return false;
        }

        try
        {
            Type? storeType = ResolveLoadedInterfaceType(TokenRevocationStoreFullName);
            if (storeType is null)
            {
                return false;
            }

            object? store = hostServices.GetService(storeType);
            if (store is null)
            {
                return false;
            }

            MethodInfo? isRevokedMethod = storeType.GetMethod("IsRevoked", [typeof(string)])
                ?? store.GetType().GetMethod("IsRevoked", [typeof(string)]);
            if (isRevokedMethod?.Invoke(store, [jti]) is true)
            {
                storeTypeName = store.GetType().Name;
                return true;
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[HostAuthServiceBridge] Could not check ITokenRevocationStore.IsRevoked('{Jti}'): {Message}",
                jti,
                ex.Message);
        }

        return false;
    }

    private static Type? ResolveLoadedInterfaceType(string fullTypeName)
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic)
            {
                continue;
            }

            Type? candidate = asm.GetType(fullTypeName, throwOnError: false);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }
}
