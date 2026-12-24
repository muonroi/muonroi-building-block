namespace Muonroi.Logging.Masking;

/// <summary>
/// Configures which keys are treated as sensitive and whether free text is scanned for secrets.
/// Keys are compared after normalization: lower-case, with <c>_</c>, <c>-</c>, <c>.</c>, <c>:</c> and spaces removed.
/// </summary>
public sealed class MLogMaskingOptions
{
    /// <summary>Keys whose values are replaced by <c>***</c>.</summary>
    public ISet<string> FullMaskKeys { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "secret", "token", "accesstoken", "refreshtoken", "idtoken", "apikey",
        "authorization", "clientsecret", "connectionstring", "privatekey", "otp", "pin", "cvv", "cvc"
    };

    /// <summary>Keys whose values keep only their last 4 characters (<c>***1234</c>).</summary>
    public ISet<string> PartialMaskKeys { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "cardnumber", "pan", "accountnumber", "phone", "phonenumber", "mobile", "email"
    };

    /// <summary>
    /// When <see langword="true"/> (default), text is scanned for JWTs, bearer tokens, e-mails, sensitive
    /// <c>key=value</c> pairs, sensitive JSON keys and Luhn-valid card numbers.
    /// </summary>
    public bool MaskContent { get; set; } = true;
}
