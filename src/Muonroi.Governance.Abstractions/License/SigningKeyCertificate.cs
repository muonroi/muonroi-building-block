using System.Globalization;
using System.Security.Cryptography;

namespace Muonroi.Governance.License;

/// <summary>
/// Certifies a (rotating) license-server signing key with a long-lived Muonroi root key.
/// <para>
/// The license server rotates its signing key periodically, so clients cannot pin it. Instead the
/// client pins the root public key (compiled into <c>Muonroi.Governance</c>) and accepts a signing key
/// only when it carries a certificate signed by that root. The certificate is self-authenticating, so
/// it is not part of the payload/proof signing data that it accompanies.
/// </para>
/// </summary>
public sealed class SigningKeyCertificate
{
    private const string SigningDataPrefix = "muonroi-signing-key-cert/v1";

    /// <summary>Identifier of the certified signing key (matches <see cref="ActivationProof.SigningKeyId"/>).</summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>PEM-encoded RSA public key of the certified signing key.</summary>
    public string PublicKeyPem { get; set; } = string.Empty;

    /// <summary>Start of the certificate validity window.</summary>
    public DateTimeOffset NotBefore { get; set; }

    /// <summary>End of the certificate validity window.</summary>
    public DateTimeOffset NotAfter { get; set; }

    /// <summary>Identifier of the root key that signed this certificate.</summary>
    public string RootKeyId { get; set; } = string.Empty;

    /// <summary>Base64 RSA-SHA384 (PKCS#1 v1.5) signature by the root key over <see cref="GetSigningData"/>.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>
    /// Builds the canonical data signed by the root key. The public key is canonicalized to its
    /// SubjectPublicKeyInfo DER form, so PEM formatting differences do not change the signed bytes.
    /// </summary>
    /// <exception cref="CryptographicException">Thrown when <see cref="PublicKeyPem"/> is not a valid RSA public key.</exception>
    /// <exception cref="ArgumentException">Thrown when <see cref="PublicKeyPem"/> contains no PEM block.</exception>
    public string GetSigningData()
    {
        using RSA rsa = RSA.Create();
        rsa.ImportFromPem(PublicKeyPem);
        string spki = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());

        return string.Join(
            "|",
            SigningDataPrefix,
            KeyId,
            RootKeyId,
            NotBefore.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            NotAfter.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            spki);
    }
}
