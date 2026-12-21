using System.Security.Cryptography;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-BCL ISO 32000-2 §7.6.4 Standard Security Handler (V=5, R=6, AES-256-CBC / CFM AESV3).
/// Implements Algorithm 2.B (hardened SHA-256/384/512 + AES-128-CBC key derivation) and
/// direct 256-bit File Encryption Key stream/string encryption with zero third-party dependencies.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type.")]
internal sealed class PdfAes256Encryptor : IPdfStreamEncryptor
{
    private const int MaxPasswordUtf8Bytes = 127;

    private static readonly byte[] ZeroIv = new byte[16];

    private readonly byte[] _fileKey;

    internal byte[] OwnerHash { get; }          // 48 bytes: hash32 || oValSalt8 || oKeySalt8
    internal byte[] UserHash { get; }           // 48 bytes: hash32 || uValSalt8 || uKeySalt8
    internal byte[] OwnerEncryptedKey { get; }  // 32 bytes: /OE
    internal byte[] UserEncryptedKey { get; }   // 32 bytes: /UE
    internal byte[] Perms { get; }              // 16 bytes: /Perms
    internal int PermissionInt { get; }
    internal byte[] FileId { get; }

    public bool EncryptMetadata => true;

    public string RequiredPdfHeader => "2.0";

    internal PdfAes256Encryptor(PdfEncryptionOptions options, byte[] fileId)
    {
        FileId = fileId;
        // ISO 32000-2 Table 22: bits 1-2 = 0, bits 7-8 = 1, bits 13-32 = 1 (-3904 base mask).
        PermissionInt = unchecked((int)(0xFFFFF0C0u | (uint)options.Permissions));

        byte[] userPwd = PreparePasswordUtf8(options.UserPassword ?? string.Empty);
        byte[] ownerPwd = PreparePasswordUtf8(
            string.IsNullOrEmpty(options.OwnerPassword) ? (options.UserPassword ?? string.Empty) : options.OwnerPassword);

        // Deterministically derive 32-byte FEK and distinct 8-byte salts from passwords + fileId + domain constants
        // so repeated renders produce reproducible encrypted PDFs while remaining cryptographically domain-separated.
        _fileKey = DeriveDeterministicMaterial("MUONROI-PDF-R6-FEK"u8, fileId, userPwd, ownerPwd, PermissionInt);
        byte[] uValSalt = DeriveDeterministicMaterial("MUONROI-PDF-R6-UVS"u8, fileId, userPwd, ownerPwd, PermissionInt)[..8];
        byte[] uKeySalt = DeriveDeterministicMaterial("MUONROI-PDF-R6-UKS"u8, fileId, userPwd, ownerPwd, PermissionInt)[..8];
        byte[] oValSalt = DeriveDeterministicMaterial("MUONROI-PDF-R6-OVS"u8, fileId, userPwd, ownerPwd, PermissionInt)[..8];
        byte[] oKeySalt = DeriveDeterministicMaterial("MUONROI-PDF-R6-OKS"u8, fileId, userPwd, ownerPwd, PermissionInt)[..8];

        // ISO 32000-2 Algorithm 8: compute /U (48 bytes) and /UE (32 bytes)
        byte[] uValidationHash = ComputeHashR6(userPwd, uValSalt, u48: null);
        UserHash = new byte[48];
        Buffer.BlockCopy(uValidationHash, 0, UserHash, 0, 32);
        Buffer.BlockCopy(uValSalt, 0, UserHash, 32, 8);
        Buffer.BlockCopy(uKeySalt, 0, UserHash, 40, 8);

        byte[] uIntermediateKey = ComputeHashR6(userPwd, uKeySalt, u48: null);
        UserEncryptedKey = EncryptAes256CbcNoPadding(uIntermediateKey, ZeroIv, _fileKey);

        // ISO 32000-2 Algorithm 9: compute /O (48 bytes) and /OE (32 bytes)
        byte[] oValidationHash = ComputeHashR6(ownerPwd, oValSalt, UserHash);
        OwnerHash = new byte[48];
        Buffer.BlockCopy(oValidationHash, 0, OwnerHash, 0, 32);
        Buffer.BlockCopy(oValSalt, 0, OwnerHash, 32, 8);
        Buffer.BlockCopy(oKeySalt, 0, OwnerHash, 40, 8);

        byte[] oIntermediateKey = ComputeHashR6(ownerPwd, oKeySalt, UserHash);
        OwnerEncryptedKey = EncryptAes256CbcNoPadding(oIntermediateKey, ZeroIv, _fileKey);

        // ISO 32000-2 Algorithm 10: compute /Perms (16 bytes, AES-256-ECB-NoPadding with FEK)
        byte[] permsPlain = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(permsPlain.AsSpan(0, 4), PermissionInt);
        permsPlain[4] = 0xFF;
        permsPlain[5] = 0xFF;
        permsPlain[6] = 0xFF;
        permsPlain[7] = 0xFF;
        permsPlain[8] = EncryptMetadata ? (byte)'T' : (byte)'F';
        permsPlain[9] = (byte)'a';
        permsPlain[10] = (byte)'d';
        permsPlain[11] = (byte)'b';
        // Bytes 12..15 remain 0x00 for deterministic output.
        Perms = EncryptAes256EcbNoPadding(_fileKey, permsPlain);
    }

    public string BuildEncryptDictionary()
    {
        return $"<< /Filter /Standard /V 5 /R 6 /Length 256 " +
               $"/CF << /StdCF << /Type /CryptFilter /CFM /AESV3 /AuthEvent /DocOpen /Length 32 >> >> " +
               $"/StmF /StdCF /StrF /StdCF /EncryptMetadata true /P {PermissionInt} " +
               $"/O <{Convert.ToHexString(OwnerHash)}> " +
               $"/U <{Convert.ToHexString(UserHash)}> " +
               $"/OE <{Convert.ToHexString(OwnerEncryptedKey)}> " +
               $"/UE <{Convert.ToHexString(UserEncryptedKey)}> " +
               $"/Perms <{Convert.ToHexString(Perms)}> >>";
    }

    /// <summary>
    /// ISO 32000-2 §7.6.3: R=6 encrypts streams and strings directly with the 32-byte FEK
    /// (no per-object MD5 key derivation), prepending a 16-byte IV with PKCS#7 padding.
    /// </summary>
    public byte[] EncryptData(byte[] plain, int objectId, int generation = 0)
    {
        byte[] iv = DeriveDeterministicIv(_fileKey, objectId, generation);

        using Aes aes = Aes.Create();
        aes.Key = _fileKey;
        byte[] cipher = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);

        byte[] output = new byte[16 + cipher.Length];
        Buffer.BlockCopy(iv, 0, output, 0, 16);
        Buffer.BlockCopy(cipher, 0, output, 16, cipher.Length);
        return output;
    }

    /// <summary>
    /// ISO 32000-2 §7.6.3: decrypts a R=6 AES-256-CBC stream or string using the 32-byte FEK directly.
    /// </summary>
    public byte[] DecryptData(byte[] encrypted, int objectId, int generation = 0)
    {
        if (encrypted.Length < 32)
            throw new PdfFormatException("PDF-ENCRYPT", "Encrypted PDF stream/string too short for AES-256-CBC.");

        ReadOnlySpan<byte> iv = encrypted.AsSpan(0, 16);
        ReadOnlySpan<byte> cipher = encrypted.AsSpan(16);

        try
        {
            using Aes aes = Aes.Create();
            aes.Key = _fileKey;
            return aes.DecryptCbc(cipher, iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException ex)
        {
            throw new PdfFormatException(
                "PDF-ENCRYPT-DECRYPT",
                $"Failed to decrypt AES-256-CBC payload for object {objectId} {generation}: {ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// Verifies a candidate user password against <see cref="UserHash"/> per ISO 32000-2 Algorithm 11.
    /// </summary>
    internal bool VerifyUserPassword(string password)
    {
        byte[] pwdBytes = PreparePasswordUtf8(password ?? string.Empty);
        byte[] uValSalt = UserHash[32..40];
        byte[] computed = ComputeHashR6(pwdBytes, uValSalt, u48: null);
        return CryptographicOperations.FixedTimeEquals(computed, UserHash.AsSpan(0, 32));
    }

    /// <summary>
    /// Verifies a candidate owner password against <see cref="OwnerHash"/> per ISO 32000-2 Algorithm 12.
    /// </summary>
    internal bool VerifyOwnerPassword(string password)
    {
        byte[] pwdBytes = PreparePasswordUtf8(password ?? string.Empty);
        byte[] oValSalt = OwnerHash[32..40];
        byte[] computed = ComputeHashR6(pwdBytes, oValSalt, UserHash);
        return CryptographicOperations.FixedTimeEquals(computed, OwnerHash.AsSpan(0, 32));
    }

    /// <summary>
    /// Recovers the 32-byte File Encryption Key from <c>/U</c> and <c>/UE</c> using the user password
    /// per ISO 32000-2 Algorithm 2.A. Throws <see cref="PdfFormatException"/> if the password is invalid.
    /// </summary>
    internal static byte[] RecoverFileKeyWithUserPassword(string password, byte[] u48, byte[] ue32)
    {
        if (u48 is null || u48.Length != 48)
            throw new PdfFormatException("PDF-ENCRYPT", "AES-256 /U entry must be exactly 48 bytes.");
        if (ue32 is null || ue32.Length != 32)
            throw new PdfFormatException("PDF-ENCRYPT", "AES-256 /UE entry must be exactly 32 bytes.");

        byte[] pwdBytes = PreparePasswordUtf8(password ?? string.Empty);
        byte[] uValSalt = u48[32..40];
        byte[] expectedHash = ComputeHashR6(pwdBytes, uValSalt, u48: null);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, u48.AsSpan(0, 32)))
            throw new PdfFormatException("PDF-ENCRYPT-AUTH", "Invalid user password for AES-256 PDF.");

        byte[] uKeySalt = u48[40..48];
        byte[] uKey = ComputeHashR6(pwdBytes, uKeySalt, u48: null);
        return DecryptAes256CbcNoPadding(uKey, ZeroIv, ue32);
    }

    /// <summary>
    /// ISO 32000-2 §7.6.4.3.4 Algorithm 2.B hardened hash computation for revision 6.
    /// </summary>
    internal static byte[] ComputeHashR6(byte[] passwordUtf8, byte[] salt8, byte[]? u48)
    {
        if (salt8 is null || salt8.Length != 8)
            throw new PdfFormatException("PDF-ENCRYPT", "Algorithm 2.B salt must be exactly 8 bytes.");
        if (u48 is not null && u48.Length != 48)
            throw new PdfFormatException("PDF-ENCRYPT", "Algorithm 2.B U vector must be null or 48 bytes.");

        int uLen = u48 is null ? 0 : 48;

        // Initial K = SHA-256(password || salt8 || u48_if_owner)
        byte[] initBuf = new byte[passwordUtf8.Length + 8 + uLen];
        Buffer.BlockCopy(passwordUtf8, 0, initBuf, 0, passwordUtf8.Length);
        Buffer.BlockCopy(salt8, 0, initBuf, passwordUtf8.Length, 8);
        if (u48 is not null)
            Buffer.BlockCopy(u48, 0, initBuf, passwordUtf8.Length + 8, 48);

        byte[] k = SHA256.HashData(initBuf);

        using Aes aes128 = Aes.Create();
        aes128.KeySize = 128;

        int round = 0;
        byte lastByte;

        do
        {
            int blockUnitLen = passwordUtf8.Length + k.Length + uLen;
            byte[] k1 = new byte[blockUnitLen * 64];

            // Build first unit, then repeat 64 times.
            Buffer.BlockCopy(passwordUtf8, 0, k1, 0, passwordUtf8.Length);
            Buffer.BlockCopy(k, 0, k1, passwordUtf8.Length, k.Length);
            if (u48 is not null)
                Buffer.BlockCopy(u48, 0, k1, passwordUtf8.Length + k.Length, 48);

            for (int rep = 1; rep < 64; rep++)
                Buffer.BlockCopy(k1, 0, k1, rep * blockUnitLen, blockUnitLen);

            // E = AES-128-CBC-NoPadding(key=K[0..16], iv=K[16..32], K1)
            aes128.Key = k[..16];
            byte[] e = aes128.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);

            // Big-endian unsigned integer E[0..16] mod 3.
            // Because 256 ≡ 1 (mod 3), sum(E[i] * 256^(15-i)) ≡ sum(E[i]) (mod 3).
            int sum = 0;
            for (int i = 0; i < 16; i++)
                sum += e[i];

            k = (sum % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e)
            };

            lastByte = e[^1];
            round++;
        }
        while (round < 64 || lastByte > round - 32);

        return k[..32];
    }

    private static byte[] PreparePasswordUtf8(string password)
    {
        if (string.IsNullOrEmpty(password))
            return Array.Empty<byte>();

        string normalized = password.Normalize(NormalizationForm.FormKC);
        byte[] utf8 = Encoding.UTF8.GetBytes(normalized);
        if (utf8.Length <= MaxPasswordUtf8Bytes)
            return utf8;

        return utf8[..MaxPasswordUtf8Bytes];
    }

    private static byte[] DeriveDeterministicMaterial(
        ReadOnlySpan<byte> domainTag,
        byte[] fileId,
        byte[] userPwd,
        byte[] ownerPwd,
        int permInt)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(domainTag);
        hasher.AppendData(fileId);

        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, userPwd.Length);
        hasher.AppendData(lenBuf);
        hasher.AppendData(userPwd);

        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, ownerPwd.Length);
        hasher.AppendData(lenBuf);
        hasher.AppendData(ownerPwd);

        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, permInt);
        hasher.AppendData(lenBuf);

        return hasher.GetHashAndReset();
    }

    private static byte[] DeriveDeterministicIv(byte[] fileKey, int objectId, int generation)
    {
        byte[] seed = new byte[fileKey.Length + 8 + 5];
        Buffer.BlockCopy(fileKey, 0, seed, 0, fileKey.Length);
        BinaryPrimitives.WriteInt32LittleEndian(seed.AsSpan(fileKey.Length, 4), objectId);
        BinaryPrimitives.WriteInt32LittleEndian(seed.AsSpan(fileKey.Length + 4, 4), generation);
        "IV256"u8.CopyTo(seed.AsSpan(fileKey.Length + 8));
        return SHA256.HashData(seed)[..16];
    }

    private static byte[] EncryptAes256CbcNoPadding(byte[] key32, byte[] iv16, byte[] plain)
    {
        using Aes aes = Aes.Create();
        aes.Key = key32;
        return aes.EncryptCbc(plain, iv16, PaddingMode.None);
    }

    private static byte[] DecryptAes256CbcNoPadding(byte[] key32, byte[] iv16, byte[] cipher)
    {
        using Aes aes = Aes.Create();
        aes.Key = key32;
        return aes.DecryptCbc(cipher, iv16, PaddingMode.None);
    }

    private static byte[] EncryptAes256EcbNoPadding(byte[] key32, byte[] plain16)
    {
        using Aes aes = Aes.Create();
        aes.Key = key32;
        return aes.EncryptEcb(plain16, PaddingMode.None);
    }
}
