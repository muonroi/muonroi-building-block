namespace Muonroi.Governance.License;

/// <summary>
/// Single-source production root public key anchor shared across <c>Muonroi.Governance.Abstractions</c>
/// and <c>Muonroi.SecurityTesting.Enterprise</c> (compiled in directly by the scanner so the scanner
/// carries zero NuGet dependency on <c>Muonroi.Governance.Abstractions</c>).
/// </summary>
internal static class LicenseRootKeyAnchor
{
    /// <summary>Identifier of the production Muonroi license root key.</summary>
    internal const string ProductionRootKeyId = "muonroi-license-root-2026";

    /// <summary>PEM-encoded RSA-4096 production root public key.</summary>
    internal const string ProductionRootPublicKeyPem = """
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
}
