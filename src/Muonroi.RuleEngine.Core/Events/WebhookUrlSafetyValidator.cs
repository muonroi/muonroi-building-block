using System.Net;
using System.Net.Sockets;

namespace Muonroi.RuleEngine.Core.Events;

/// <summary>
/// Validates outbound webhook URLs against SSRF attack vectors by blocking loopback,
/// private IP ranges, link-local, and cloud metadata addresses.
/// </summary>
internal static class WebhookUrlSafetyValidator
{
    private const string BlockedUrlErrorCode = "RULE_ENGINE:WEBHOOK_BLOCKED_URL";
    private const string BlockedUrlMessage = "URL targets a blocked network address";

    /// <summary>
    /// Validates that the specified webhook URL is a safe absolute HTTP/HTTPS address.
    /// </summary>
    /// <param name="url">The webhook URL to validate.</param>
    /// <param name="logger">Optional logger for diagnostic events.</param>
    internal static async Task ValidateAsync(string? url, IMLog? logger = null)
    {
        MGuard.State(!string.IsNullOrWhiteSpace(url), "URL must not be null or empty", BlockedUrlErrorCode);

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri is null)
        {
            MGuard.Fail<Uri>("URL is not a valid absolute URI", BlockedUrlErrorCode);
        }

        MGuard.State(
            uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase),
            $"URL scheme '{uri.Scheme}' is not allowed; only http and https are permitted",
            BlockedUrlErrorCode);

        if (IPAddress.TryParse(uri.Host, out IPAddress? literalIp))
        {
            MGuard.State(!IsBlockedAddress(literalIp), BlockedUrlMessage, BlockedUrlErrorCode);
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(uri.Host);
        }
        catch (SocketException ex)
        {
            // Host is currently unresolvable; log at debug level and let HttpClient surface the failure naturally.
            logger?.Debug("DNS resolution failed during webhook URL safety validation for host {Host}: {Message}", uri.Host, ex.Message);
            return;
        }

        foreach (IPAddress ip in addresses)
        {
            MGuard.State(!IsBlockedAddress(ip), BlockedUrlMessage, BlockedUrlErrorCode);
        }
    }

    private static bool IsBlockedAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal)
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] bytes = ip.GetAddressBytes();
            byte b0 = bytes[0];
            byte b1 = bytes[1];

            // Block 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, and 169.254.0.0/16 (link-local / cloud metadata).
            if (b0 == 10
                || (b0 == 172 && b1 >= 16 && b1 <= 31)
                || (b0 == 192 && b1 == 168)
                || (b0 == 169 && b1 == 254))
            {
                return true;
            }
        }

        return false;
    }
}
