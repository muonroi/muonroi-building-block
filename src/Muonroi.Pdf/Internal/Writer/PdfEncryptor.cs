using System.Security.Cryptography;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-BCL ISO 32000-1 §7.6 Standard Security Handler (V=4, R=4, AES-128-CBC / CFM AESV2).
/// Zero third-party dependencies — uses only <see cref="MD5"/> and <see cref="Aes"/> from .NET BCL.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type.")]
internal sealed class PdfEncryptor : IPdfStreamEncryptor
{
    public bool EncryptMetadata => true;

    public string RequiredPdfHeader => "1.7";
    private static readonly byte[] PasswordPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41,
        0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80,
        0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A
    ];

    private static readonly byte[] AesSalt = "sAlT"u8.ToArray();

    private readonly byte[] _fileKey;
    internal byte[] OwnerHash { get; }
    internal byte[] UserHash { get; }
    internal int PermissionInt { get; }
    internal byte[] FileId { get; }

    internal PdfEncryptor(PdfEncryptionOptions options, byte[] fileId)
    {
        FileId = fileId;
        // ISO 32000-1 Table 22: bits 1-2 must be 0, bits 7-8 = 1, bits 13-32 = 1 (-3904 base mask).
        PermissionInt = unchecked((int)(0xFFFFF0C0u | (uint)options.Permissions));

        string userPwd = options.UserPassword ?? string.Empty;
        string ownerPwd = string.IsNullOrEmpty(options.OwnerPassword) ? userPwd : options.OwnerPassword;

        OwnerHash = ComputeOwnerHash(ownerPwd, userPwd);
        _fileKey = ComputeFileEncryptionKey(userPwd, OwnerHash, PermissionInt, FileId);
        UserHash = ComputeUserHash(_fileKey, FileId);
    }

    public string BuildEncryptDictionary()
    {
        return $"<< /Filter /Standard /V 4 /R 4 /Length 128 " +
               $"/CF << /StdCF << /Type /CryptFilter /CFM /AESV2 /AuthEvent /DocOpen /Length 16 >> >> " +
               $"/StmF /StdCF /StrF /StdCF /P {PermissionInt} " +
               $"/O <{Convert.ToHexString(OwnerHash)}> " +
               $"/U <{Convert.ToHexString(UserHash)}> >>";
    }

    public byte[] EncryptData(byte[] plain, int objectId, int generation = 0)
    {
        byte[] objKey = DeriveObjectKey(objectId, generation);
        byte[] iv = DeriveDeterministicIv(objKey, objectId, generation);

        using Aes aes = Aes.Create();
        aes.Key = objKey;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using ICryptoTransform enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(plain, 0, plain.Length);

        byte[] output = new byte[16 + cipher.Length];
        Buffer.BlockCopy(iv, 0, output, 0, 16);
        Buffer.BlockCopy(cipher, 0, output, 16, cipher.Length);
        return output;
    }

    public byte[] DecryptData(byte[] encrypted, int objectId, int generation = 0)
    {
        if (encrypted.Length < 32)
            throw new PdfFormatException("PDF-ENCRYPT", "Encrypted PDF stream/string too short for AES-128-CBC.");

        byte[] objKey = DeriveObjectKey(objectId, generation);
        byte[] iv = encrypted[..16];

        using Aes aes = Aes.Create();
        aes.Key = objKey;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using ICryptoTransform dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(encrypted, 16, encrypted.Length - 16);
    }

    private byte[] DeriveObjectKey(int objectId, int generation)
    {
        // ISO 32000-1 Algorithm 1 (with AES salt "sAlT"): MD5(fileKey || objId_LE3 || gen_LE2 || "sAlT")[0..15]
        byte[] input = new byte[_fileKey.Length + 5 + 4];
        Buffer.BlockCopy(_fileKey, 0, input, 0, _fileKey.Length);
        int o = _fileKey.Length;
        input[o]     = (byte)(objectId & 0xFF);
        input[o + 1] = (byte)((objectId >> 8) & 0xFF);
        input[o + 2] = (byte)((objectId >> 16) & 0xFF);
        input[o + 3] = (byte)(generation & 0xFF);
        input[o + 4] = (byte)((generation >> 8) & 0xFF);
        Buffer.BlockCopy(AesSalt, 0, input, o + 5, 4);

        return MD5.HashData(input); // 16 bytes for 128-bit AES
    }

    // Deterministic per-object IV derived from (objKey, objId, gen) so encrypted PDFs remain reproducible
    // while using a distinct 128-bit IV per object.
    private static byte[] DeriveDeterministicIv(byte[] objKey, int objectId, int generation)
    {
        byte[] seed = new byte[objKey.Length + 8];
        Buffer.BlockCopy(objKey, 0, seed, 0, objKey.Length);
        BinaryPrimitives.WriteInt32LittleEndian(seed.AsSpan(objKey.Length, 4), objectId);
        BinaryPrimitives.WriteInt32LittleEndian(seed.AsSpan(objKey.Length + 4, 4), generation);
        return SHA256.HashData(seed)[..16];
    }

    private static byte[] PadPassword(string pwd)
    {
        byte[] raw = Encoding.Latin1.GetBytes(pwd);
        byte[] padded = new byte[32];
        int copyLen = Math.Min(raw.Length, 32);
        Buffer.BlockCopy(raw, 0, padded, 0, copyLen);
        if (copyLen < 32)
            Buffer.BlockCopy(PasswordPadding, 0, padded, copyLen, 32 - copyLen);
        return padded;
    }

    private static byte[] ComputeOwnerHash(string ownerPwd, string userPwd)
    {
        // ISO 32000-1 Algorithm 3 (Revision 4: 50 MD5 rounds + 20 RC4 iterations)
        byte[] hash = MD5.HashData(PadPassword(ownerPwd));
        for (int i = 0; i < 50; i++)
            hash = MD5.HashData(hash);

        byte[] data = PadPassword(userPwd);
        for (int i = 0; i < 20; i++)
        {
            byte[] iterKey = new byte[16];
            for (int j = 0; j < 16; j++)
                iterKey[j] = (byte)(hash[j] ^ i);
            data = Rc4(iterKey, data);
        }
        return data;
    }

    private static byte[] ComputeFileEncryptionKey(string userPwd, byte[] ownerHash, int permInt, byte[] fileId)
    {
        // ISO 32000-1 Algorithm 2 (Revision 4: 128-bit key, 50 MD5 rounds)
        byte[] paddedUser = PadPassword(userPwd);
        byte[] permBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(permBytes, permInt);

        using var ms = new MemoryStream();
        ms.Write(paddedUser);
        ms.Write(ownerHash);
        ms.Write(permBytes);
        ms.Write(fileId);

        byte[] hash = MD5.HashData(ms.ToArray());
        for (int i = 0; i < 50; i++)
            hash = MD5.HashData(hash);
        return hash; // 16 bytes
    }

    private static byte[] ComputeUserHash(byte[] fileKey, byte[] fileId)
    {
        // ISO 32000-1 Algorithm 5 (Revision 4)
        byte[] combined = new byte[PasswordPadding.Length + fileId.Length];
        Buffer.BlockCopy(PasswordPadding, 0, combined, 0, PasswordPadding.Length);
        Buffer.BlockCopy(fileId, 0, combined, PasswordPadding.Length, fileId.Length);

        byte[] data = MD5.HashData(combined);
        for (int i = 0; i < 20; i++)
        {
            byte[] iterKey = new byte[16];
            for (int j = 0; j < 16; j++)
                iterKey[j] = (byte)(fileKey[j] ^ i);
            data = Rc4(iterKey, data);
        }

        // Pad to 32 bytes (last 16 bytes are arbitrary per spec; use fixed zeros for determinism).
        byte[] result = new byte[32];
        Buffer.BlockCopy(data, 0, result, 0, 16);
        return result;
    }

    private static byte[] Rc4(byte[] key, byte[] input)
    {
        byte[] s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;

        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        byte[] output = new byte[input.Length];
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
}
