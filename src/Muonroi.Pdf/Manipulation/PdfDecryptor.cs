// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using System.Security.Cryptography;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Manipulation;

/// <summary>
/// Standard security handler decryption for existing-PDF manipulation
/// (ISO 32000-1 §7.6 / ISO 32000-2 §7.6.4), revisions R=2..6:
/// RC4-40/128 (V=1/2, V=4 CFM V2), AES-128-CBC (V=4 CFM AESV2) and
/// AES-256-CBC (V=5 CFM AESV3, R=5 SHA-256 and R=6 Algorithm 2.B).
/// Pure managed BCL only (MD5/SHA/AES from System.Security.Cryptography,
/// RC4 implemented here as in the writer). The R=6 hardened hash is reused
/// from the writer's <see cref="PdfAes256Encryptor.ComputeHashR6"/>.
///
/// Limits: certificate/public-key handlers, /SubFilter handlers and
/// revisions outside 2..6 are rejected. R&lt;=4 passwords are treated as
/// Latin-1 byte strings (the spec's PDFDocEncoding is byte-oriented);
/// R=5/6 passwords are SASLprep-approximated (Unicode FormKC) UTF-8
/// truncated to 127 bytes, matching the writer.
/// </summary>
internal sealed class PdfDecryptor
{
    internal enum Cipher { Identity, Rc4, Aes128, Aes256 }

    private const int MaxPasswordChars = 4096;

    private static readonly byte[] PasswordPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41,
        0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80,
        0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private readonly byte[] _fileKey;
    private readonly Cipher _streamCipher;
    private readonly Cipher _stringCipher;

    public bool EncryptMetadata { get; }

    private PdfDecryptor(byte[] fileKey, Cipher streamCipher, Cipher stringCipher, bool encryptMetadata)
    {
        _fileKey = fileKey;
        _streamCipher = streamCipher;
        _stringCipher = stringCipher;
        EncryptMetadata = encryptMetadata;
    }

    /// <summary>
    /// Authenticates one of <paramref name="candidates"/> (each tried as user
    /// then owner password) against the trailer /Encrypt dictionary.
    /// </summary>
    public static PdfDecryptor Authenticate(PdfDict encrypt, byte[]? fileId,
        IReadOnlyList<string> candidates, bool anySupplied)
    {
        string? filter = encrypt.GetName("Filter") ?? "Standard";
        if (filter != "Standard" || encrypt.Get("SubFilter") is not null)
            throw new PdfSecurityException("manipulation.unsupported-security-handler",
                $"Security handler '/{filter}' is not supported; only the Standard password handler (R=2..6) can be decrypted.");
        int v = Int(encrypt, "V", 0);
        int r = Int(encrypt, "R", 0);
        if (r is < 2 or > 6 || v is < 1 or > 5)
            throw new PdfSecurityException("manipulation.unsupported-security-handler",
                $"Standard security handler V={v} R={r} is not supported (supported: V=1..5, R=2..6).");
        foreach (string candidate in candidates)
            if (candidate.Length > MaxPasswordChars)
                throw new PdfSecurityException("manipulation.password-too-long",
                    $"Password exceeds {MaxPasswordChars} characters.");

        bool encryptMetadata = encrypt.Get("EncryptMetadata") is not PdfBool { Value: false };
        var (streamCipher, stringCipher, keyBytes) = ResolveCiphers(encrypt, v, r);

        byte[]? fileKey = null;
        foreach (string candidate in candidates)
        {
            fileKey = r <= 4
                ? TryAuthenticateLegacy(encrypt, fileId ?? [], candidate, r, keyBytes, encryptMetadata)
                : TryAuthenticateAes256(encrypt, candidate, r);
            if (fileKey is not null) break;
        }
        if (fileKey is null)
            throw new PdfSecurityException(
                anySupplied ? "manipulation.wrong-password" : "manipulation.encrypted",
                anySupplied
                    ? "The supplied password does not match the document's user or owner password."
                    : "The document is password-protected; supply PdfOpenOptions with the user or owner password.");
        return new PdfDecryptor(fileKey, streamCipher, stringCipher, encryptMetadata);
    }

    private static (Cipher Stream, Cipher String, int KeyBytes) ResolveCiphers(PdfDict encrypt, int v, int r)
    {
        if (v <= 2)
        {
            int bits = Int(encrypt, "Length", 40);
            return (Cipher.Rc4, Cipher.Rc4, KeyBytes(bits, r));
        }
        if (v == 5)
            return (Cipher.Aes256, Cipher.Aes256, 32);
        // V=4 crypt filters (V=3 is undocumented/reserved; treat like V=4).
        var cf = encrypt.Get("CF") as PdfDict;
        Cipher For(string key)
        {
            string name = encrypt.GetName(key) ?? "StdCF";
            if (name == "Identity") return Cipher.Identity;
            var entry = cf?.Get(name) as PdfDict;
            return entry?.GetName("CFM") switch
            {
                "V2" => Cipher.Rc4,
                "AESV2" => Cipher.Aes128,
                "AESV3" => Cipher.Aes256,
                "None" => Cipher.Identity,
                null => throw new PdfFormatException("manipulation.encrypt-dict",
                    $"Crypt filter '/{name}' is missing or has no /CFM."),
                var other => throw new PdfSecurityException("manipulation.unsupported-security-handler",
                    $"Crypt filter method '/{other}' is not supported."),
            };
        }
        int lengthBits = Int(encrypt, "Length", 0);
        int keyBytes = lengthBits > 0 ? KeyBytes(lengthBits, r) : 16;
        return (For("StmF"), For("StrF"), keyBytes);
    }

    private static int KeyBytes(int bits, int r)
    {
        if (bits is < 40 or > 256 || bits % 8 != 0)
            throw new PdfFormatException("manipulation.encrypt-dict",
                $"Encryption key length {bits} bits is invalid.");
        return r == 2 ? 5 : bits / 8;
    }

    // ---- R=2..4 (ISO 32000-1 Algorithms 2-7) ----

    private static byte[]? TryAuthenticateLegacy(PdfDict encrypt, byte[] fileId,
        string password, int r, int keyBytes, bool encryptMetadata)
    {
        byte[] o = RequiredString(encrypt, "O", 32);
        byte[] u = RequiredString(encrypt, "U", 32);
        int p = Int(encrypt, "P", 0);

        byte[] padded = PadPassword(password);
        byte[] key = ComputeLegacyKey(padded, o, p, fileId, r, keyBytes, encryptMetadata);
        if (CheckUserLegacy(key, u, fileId, r)) return key;

        // Owner password: recover the padded user password from /O (Algorithm 7).
        byte[] ownerKey = OwnerKey(padded, r, keyBytes);
        byte[] userPadded = r == 2
            ? Rc4(ownerKey, o)
            : Rc4Iterated(ownerKey, o, decrypt: true);
        key = ComputeLegacyKey(userPadded, o, p, fileId, r, keyBytes, encryptMetadata);
        return CheckUserLegacy(key, u, fileId, r) ? key : null;
    }

    private static byte[] PadPassword(string password)
    {
        byte[] raw = Encoding.Latin1.GetBytes(password);
        var padded = new byte[32];
        int copy = Math.Min(raw.Length, 32);
        Buffer.BlockCopy(raw, 0, padded, 0, copy);
        if (copy < 32) Buffer.BlockCopy(PasswordPadding, 0, padded, copy, 32 - copy);
        return padded;
    }

    private static byte[] ComputeLegacyKey(byte[] paddedPassword, byte[] o, int p,
        byte[] fileId, int r, int keyBytes, bool encryptMetadata)
    {
        using var ms = new MemoryStream();
        ms.Write(paddedPassword);
        ms.Write(o);
        Span<byte> pBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pBytes, p);
        ms.Write(pBytes);
        ms.Write(fileId);
        if (r >= 4 && !encryptMetadata) ms.Write([0xFF, 0xFF, 0xFF, 0xFF]);
        byte[] hash = MD5.HashData(ms.ToArray());
        if (r >= 3)
            for (int i = 0; i < 50; i++)
                hash = MD5.HashData(hash.AsSpan(0, keyBytes));
        return hash[..keyBytes];
    }

    private static bool CheckUserLegacy(byte[] key, byte[] u, byte[] fileId, int r)
    {
        if (r == 2)
            return CryptographicOperations.FixedTimeEquals(Rc4(key, PasswordPadding), u);
        byte[] data = MD5.HashData([.. PasswordPadding, .. fileId]);
        data = Rc4Iterated(key, data, decrypt: false);
        return CryptographicOperations.FixedTimeEquals(data, u.AsSpan(0, 16));
    }

    private static byte[] OwnerKey(byte[] paddedOwnerPassword, int r, int keyBytes)
    {
        byte[] hash = MD5.HashData(paddedOwnerPassword);
        if (r >= 3)
            for (int i = 0; i < 50; i++) hash = MD5.HashData(hash);
        return hash[..keyBytes];
    }

    /// <summary>20 RC4 passes with key XORed by iteration index (encrypt 0..19, decrypt 19..0).</summary>
    private static byte[] Rc4Iterated(byte[] key, byte[] data, bool decrypt)
    {
        for (int step = 0; step < 20; step++)
        {
            int i = decrypt ? 19 - step : step;
            var iterKey = new byte[key.Length];
            for (int j = 0; j < key.Length; j++) iterKey[j] = (byte)(key[j] ^ i);
            data = Rc4(iterKey, data);
        }
        return data;
    }

    // ---- R=5/6 (ISO 32000-2 Algorithms 2.A/11/12) ----

    private static byte[]? TryAuthenticateAes256(PdfDict encrypt, string password, int r)
    {
        byte[] u = RequiredString(encrypt, "U", 48);
        byte[] o = RequiredString(encrypt, "O", 48);
        byte[] ue = RequiredString(encrypt, "UE", 32);
        byte[] oe = RequiredString(encrypt, "OE", 32);
        byte[] pwd = PreparePasswordUtf8(password);

        byte[] Hash(byte[] salt, byte[]? u48) => r == 5
            ? SHA256.HashData(u48 is null ? [.. pwd, .. salt] : [.. pwd, .. salt, .. u48])
            : PdfAes256Encryptor.ComputeHashR6(pwd, salt, u48);

        if (CryptographicOperations.FixedTimeEquals(Hash(u[32..40], null), u.AsSpan(0, 32)))
            return AesCbcNoPadding(Hash(u[40..48], null), ue, encrypt: false);
        if (CryptographicOperations.FixedTimeEquals(Hash(o[32..40], u), o.AsSpan(0, 32)))
            return AesCbcNoPadding(Hash(o[40..48], u), oe, encrypt: false);
        return null;
    }

    private static byte[] PreparePasswordUtf8(string password)
    {
        if (password.Length == 0) return [];
        byte[] utf8 = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC));
        return utf8.Length <= 127 ? utf8 : utf8[..127];
    }

    // ---- Per-object decryption ----

    public byte[] DecryptString(byte[] data, int objectNumber, int generation) =>
        Decrypt(data, _stringCipher, objectNumber, generation);

    public byte[] DecryptStream(byte[] data, int objectNumber, int generation, PdfDict dict)
    {
        // A /Crypt filter in the stream's own filter chain names the crypt
        // filter to apply (commonly /Identity for embedded-file streams);
        // otherwise the document /StmF filter applies.
        Cipher cipher = _streamCipher;
        if (CryptFilterName(dict) is { } name)
            cipher = name == "Identity" ? Cipher.Identity : _streamCipher;
        return Decrypt(data, cipher, objectNumber, generation);
    }

    private byte[] Decrypt(byte[] data, Cipher cipher, int objectNumber, int generation)
    {
        if (data.Length == 0 || cipher == Cipher.Identity) return data;
        try
        {
            return cipher switch
            {
                Cipher.Rc4 => Rc4(ObjectKey(objectNumber, generation, aes: false), data),
                Cipher.Aes128 => AesCbc(ObjectKey(objectNumber, generation, aes: true), data),
                Cipher.Aes256 => AesCbc(_fileKey, data),
                _ => data,
            };
        }
        catch (CryptographicException ex)
        {
            throw new PdfFormatException("manipulation.decrypt",
                $"Failed to decrypt object {objectNumber} {generation}; the file is corrupt or the password does not match this object.", ex);
        }
    }

    private byte[] ObjectKey(int objectNumber, int generation, bool aes)
    {
        // ISO 32000-1 Algorithm 1: MD5(fileKey || objNum_LE3 || gen_LE2 [|| "sAlT"]).
        var input = new byte[_fileKey.Length + 5 + (aes ? 4 : 0)];
        Buffer.BlockCopy(_fileKey, 0, input, 0, _fileKey.Length);
        int o = _fileKey.Length;
        input[o] = (byte)objectNumber;
        input[o + 1] = (byte)(objectNumber >> 8);
        input[o + 2] = (byte)(objectNumber >> 16);
        input[o + 3] = (byte)generation;
        input[o + 4] = (byte)(generation >> 8);
        if (aes) "sAlT"u8.CopyTo(input.AsSpan(o + 5));
        byte[] hash = MD5.HashData(input);
        int length = aes ? 16 : Math.Min(_fileKey.Length + 5, 16);
        return hash[..length];
    }

    private static byte[] AesCbc(byte[] key, byte[] data)
    {
        if (data.Length < 32 || (data.Length - 16) % 16 != 0)
            throw new PdfFormatException("manipulation.decrypt",
                "AES-encrypted string/stream has an invalid length.");
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data.AsSpan(16), data.AsSpan(0, 16), PaddingMode.PKCS7);
    }

    private static byte[] AesCbcNoPadding(byte[] key, byte[] data, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return encrypt
            ? aes.EncryptCbc(data, new byte[16], PaddingMode.None)
            : aes.DecryptCbc(data, new byte[16], PaddingMode.None);
    }

    internal static byte[] Rc4(byte[] key, byte[] input)
    {
        var s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }
        var output = new byte[input.Length];
        int a = 0, b = 0;
        for (int k = 0; k < input.Length; k++)
        {
            a = (a + 1) & 0xFF;
            b = (b + s[a]) & 0xFF;
            (s[a], s[b]) = (s[b], s[a]);
            output[k] = (byte)(input[k] ^ s[(s[a] + s[b]) & 0xFF]);
        }
        return output;
    }

    private static string? CryptFilterName(PdfDict dict)
    {
        var filters = new List<string>();
        switch (dict.Get("Filter"))
        {
            case PdfName n: filters.Add(n.Value); break;
            case PdfArray a:
                foreach (var item in a.Items)
                    if (item is PdfName fn) filters.Add(fn.Value);
                break;
        }
        int idx = filters.IndexOf("Crypt");
        if (idx < 0) return null;
        PdfDict? parms = (dict.Get("DecodeParms") ?? dict.Get("DP")) switch
        {
            PdfDict d => d,
            PdfArray a when idx < a.Items.Count => a.Items[idx] as PdfDict,
            _ => null,
        };
        return parms?.GetName("Name") ?? "Identity";
    }

    private static int Int(PdfDict dict, string key, int fallback) =>
        dict.Get(key) is PdfNumber n ? (int)n.Value : fallback;

    private static byte[] RequiredString(PdfDict dict, string key, int length)
    {
        if (dict.Get(key) is not PdfString s || s.Bytes.Length != length)
            throw new PdfFormatException("manipulation.encrypt-dict",
                $"Encryption dictionary /{key} must be a {length}-byte string.");
        return s.Bytes;
    }
}
