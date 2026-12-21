namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Common contract for ISO 32000 PDF stream and string encryption handlers
/// (AES-128 V=4 R=4 and AES-256 V=5 R=6).
/// </summary>
internal interface IPdfStreamEncryptor
{
    /// <summary>Builds the PDF <c>/Encrypt</c> indirect dictionary body.</summary>
    string BuildEncryptDictionary();

    /// <summary>Encrypts a PDF stream or string payload for the specified indirect object.</summary>
    byte[] EncryptData(byte[] plain, int objectId, int generation = 0);

    /// <summary>Decrypts a PDF stream or string payload for the specified indirect object.</summary>
    byte[] DecryptData(byte[] encrypted, int objectId, int generation = 0);

    /// <summary>Indicates whether document metadata streams are encrypted (<c>/EncryptMetadata</c>).</summary>
    bool EncryptMetadata { get; }

    /// <summary>Minimum PDF header version required by this security handler (e.g. <c>"1.7"</c> or <c>"2.0"</c>).</summary>
    string RequiredPdfHeader { get; }
}
