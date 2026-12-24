namespace Muonroi.Governance.License;

/// <summary>
/// Root public keys trusted to certify license-server signing keys.
/// <para>
/// The trust anchors are compiled in and deliberately NOT configurable: a host that could point
/// verification at its own key (the old <see cref="LicenseConfigs.PublicKeyPath"/> behaviour) could
/// self-sign an Enterprise license. Tests construct custom anchors through the internal constructor.
/// </para>
/// </summary>
internal sealed class LicenseTrustAnchors
{
    /// <summary>Identifier of the production Muonroi license root key.</summary>
    internal const string ProductionRootKeyId = "muonroi-license-root-2026";

    private const string ProductionRootPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEA4jVkooxVTDMqmjWcUqW9
        4ZTUt+0S9SfXs0DOTkNT3K44fa0mf4FxYlyxwH1O7oqXEyPIG/pV/0+6ZNNZzb6z
        /hSAqLJP2mTsHFBj3FfbtJMX7jN7zVFPGI8OjSC+CqLegFAXzsnLOtJSLE/NGGNT
        KEpRzE7OgOM6S3XQCjpxAsJN7SgV11F+l4ptXso8sIAj+ZCXYiP3VH0se+6rQ26a
        CSLGFnfvApSBlpefBtGaE2l97SplmcRlSvlYbF9PV0gSr92cOYV3p40qnAPwqeIe
        JCeCxkDh1LD31LI2I+2LJThW5UevfKHmRdwoozVXdD4AcRHg84IwzSJnJr6NMHl3
        DXZc1L7OO77FCcWp67HOp4fDs9y8Q3PZ0kMsUOzQI1bAs7YoqMR9rrPw38qD2Utw
        dH+F/UgYP/EfaY6Z7lp/UPeU1PckWXC5Krf2mzulHuxyfIcyDrnRHXKq9ywgVByT
        ONSaIpeutufNg7peAlHlIbkwX+rYYbLe+SjSx/kOvMW2I06OCJ7GJWPgHiPfyysW
        S3wdi92/2ffnG3SzAENvChk3x84ASHihEBFaSzmgYnSnmkOw3ICofade467hh4tL
        QGbmjVSQzanO/a0UPzVYpYob1GQ/THS+ufVX5jqZ3OsqPy7Gau5v+gL/3TxKWTSS
        k00E7ILoMxaTRnMXUsSlsr0CAwEAAQ==
        -----END PUBLIC KEY-----
        """;

    private readonly Dictionary<string, byte[]> _rootSpkiById;

    /// <summary>Anchors containing only the production Muonroi root key.</summary>
    internal static LicenseTrustAnchors Embedded { get; } = new(
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProductionRootKeyId] = ProductionRootPublicKeyPem
        });

    /// <summary>Creates anchors from root key id → PEM public key pairs.</summary>
    internal LicenseTrustAnchors(IReadOnlyDictionary<string, string> rootPublicKeyPemById)
    {
        MGuard.NotNull(rootPublicKeyPemById);
        _rootSpkiById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in rootPublicKeyPemById)
        {
            using RSA rsa = RSA.Create();
            rsa.ImportFromPem(entry.Value);
            _rootSpkiById[entry.Key] = rsa.ExportSubjectPublicKeyInfo();
        }
    }

    /// <summary>True when <paramref name="key"/> is one of the trusted root keys itself.</summary>
    internal bool IsRootKey(RSA key)
    {
        MGuard.NotNull(key);
        byte[] spki = key.ExportSubjectPublicKeyInfo();
        return _rootSpkiById.Values.Any(root => root.AsSpan().SequenceEqual(spki));
    }

    /// <summary>
    /// Verifies <paramref name="certificate"/> against the trusted roots and, on success, returns the
    /// certified signing key. The caller owns (and must dispose) the returned key.
    /// </summary>
    internal RSA? TryCreateCertifiedKey(SigningKeyCertificate certificate, DateTimeOffset now, out string? error)
    {
        MGuard.NotNull(certificate);

        if (!_rootSpkiById.TryGetValue(certificate.RootKeyId ?? string.Empty, out byte[]? rootSpki))
        {
            error = $"Signing key certificate root '{certificate.RootKeyId}' is not trusted.";
            return null;
        }

        if (now < certificate.NotBefore || now > certificate.NotAfter)
        {
            error = $"Signing key certificate for '{certificate.KeyId}' is outside its validity window.";
            return null;
        }

        byte[] signature;
        string signingData;
        try
        {
            signature = Convert.FromBase64String(certificate.Signature ?? string.Empty);
            signingData = certificate.GetSigningData();
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            error = $"Signing key certificate for '{certificate.KeyId}' is malformed: {ex.Message}";
            return null;
        }

        using RSA root = RSA.Create();
        root.ImportSubjectPublicKeyInfo(rootSpki, out _);
        if (!root.VerifyData(Encoding.UTF8.GetBytes(signingData), signature, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1))
        {
            error = $"Signing key certificate signature for '{certificate.KeyId}' is invalid.";
            return null;
        }

        RSA signingKey = RSA.Create();
        signingKey.ImportFromPem(certificate.PublicKeyPem);
        error = null;
        return signingKey;
    }
}
