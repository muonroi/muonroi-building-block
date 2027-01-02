#pragma warning disable CS1591
namespace Muonroi.Pdf.Manipulation;

/// <summary>
/// Credentials for opening a password-protected (Standard security handler)
/// PDF with <see cref="PdfManipulator"/>. Added in Muonroi.Pdf 1.2.0.
///
/// <para>Each supplied password is tried as both the user password and the
/// owner password, so callers do not need to know which one they hold:
/// <see cref="Password"/> first, then <see cref="OwnerPassword"/>. When no
/// password is supplied the empty password is tried automatically, which
/// opens permissions-only protected documents (empty user password) exactly
/// like desktop readers do. Output documents produced by manipulation are
/// always written unencrypted.</para>
///
/// <para>Supported: Standard handler revisions R=2..6 — RC4-40, RC4-128,
/// AES-128 (V=4 crypt filters) and AES-256 (V=5, R=5 and R=6). Public-key
/// (certificate) handlers and other filters are rejected with
/// <see cref="Muonroi.Pdf.Abstractions.Exceptions.PdfSecurityException"/>.</para>
/// </summary>
public sealed record PdfOpenOptions
{
    /// <summary>User password (tried as owner password too when it does not match as user).</summary>
    public string? Password { get; init; }

    /// <summary>Owner password (tried as user password too when it does not match as owner).</summary>
    public string? OwnerPassword { get; init; }

    internal bool HasPassword => Password is not null || OwnerPassword is not null;

    internal IReadOnlyList<string> Candidates()
    {
        var list = new List<string>(2);
        if (Password is not null) list.Add(Password);
        if (OwnerPassword is not null && OwnerPassword != Password) list.Add(OwnerPassword);
        if (list.Count == 0) list.Add(string.Empty);
        return list;
    }
}
