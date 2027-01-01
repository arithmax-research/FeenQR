using System.Net;
using System.Net.Sockets;

namespace Server.Services;

/// <summary>
/// SSRF protection for server-side fetches of user-supplied URLs.
/// Rejects non-http(s) schemes and any host resolving to loopback / private / link-local / metadata ranges.
/// </summary>
public static class OutboundUrlGuard
{
    public static bool IsPrivateOrReserved(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0
                || b[0] == 10
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // CGNAT
                || (b[0] == 169 && b[1] == 254)                 // link-local + cloud metadata
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || b[0] >= 224;                                 // multicast / reserved
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return true;
            var b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC; // fc00::/7 unique local
        }
        return true;
    }

    /// <summary>Returns null when the URL is safe, otherwise a short reason.</summary>
    public static async Task<string?> ValidatePublicUrlAsync(Uri uri, CancellationToken ct = default)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return "Only HTTP and HTTPS URLs are allowed.";
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return "URLs with embedded credentials are not allowed.";

        var host = uri.DnsSafeHost;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return "Host is not allowed.";

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = new[] { literal };
        else
        {
            try { addresses = await Dns.GetHostAddressesAsync(host, ct); }
            catch { return "Host could not be resolved."; }
        }

        if (addresses.Length == 0) return "Host could not be resolved.";
        foreach (var ip in addresses)
            if (IsPrivateOrReserved(ip)) return "Host resolves to a non-public address.";
        return null;
    }

    public static async Task<string?> ValidatePublicUrlAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "Invalid URL.";
        return await ValidatePublicUrlAsync(uri, ct);
    }
}
