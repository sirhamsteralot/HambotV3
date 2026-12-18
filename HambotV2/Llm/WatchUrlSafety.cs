using System.Net;
using System.Net.Sockets;

namespace HambotV2.Llm
{
    /// <summary>
    /// SSRF guard for user-supplied URLs (FR-237 watch tasks): only public http(s) targets may be
    /// fetched. Loopback, link-local, private, carrier-grade NAT, multicast, and reserved ranges
    /// are rejected — for the initial URL and, via the downloader, every redirect hop. Hostnames
    /// are resolved and every returned address must be public (no round-robin bypass).
    /// </summary>
    internal static class WatchUrlSafety
    {
        /// <summary>True when the URL is an absolute http(s) URL whose target is a public address.</summary>
        public static async Task<bool> IsPublicTargetAsync(string url, CancellationToken cancellationToken = default)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return false;

            return await IsPublicTargetAsync(uri, cancellationToken);
        }

        /// <summary>True when the URI's host resolves exclusively to public addresses.</summary>
        public static async Task<bool> IsPublicTargetAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            if (uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6)
                return IPAddress.TryParse(uri.Host, out IPAddress? literal) && IsPublicAddress(literal);

            IPAddress[] addresses;
            try
            {
                addresses = await Dns.GetHostAddressesAsync(uri.Host, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return false;
            }
            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }

        private static bool IsPublicAddress(IPAddress address)
        {
            if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return false;

            byte[] bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // IPv4-mapped (::ffff:a.b.c.d) and IPv4-compatible (::a.b.c.d) embed a v4 address.
                bool firstTenZero = bytes.Take(10).All(b => b == 0);
                if (firstTenZero && bytes[10] == 0xFF && bytes[11] == 0xFF)
                    return IsPublicIPv4(bytes[12], bytes[13], bytes[14], bytes[15]);
                if (bytes.Take(12).All(b => b == 0))
                    return IsPublicIPv4(bytes[12], bytes[13], bytes[14], bytes[15]);
                // fc00::/7 unique-local.
                if ((bytes[0] & 0xFE) == 0xFC)
                    return false;
                return true;
            }

            return IsPublicIPv4(bytes[0], bytes[1], bytes[2], bytes[3]);
        }

        private static bool IsPublicIPv4(byte a, byte b, byte c, byte d)
        {
            // 0.0.0.0/8 "this network".
            if (a == 0) return false;
            // 10.0.0.0/8 private.
            if (a == 10) return false;
            // 100.64.0.0/10 carrier-grade NAT.
            if (a == 100 && b >= 64 && b <= 127) return false;
            // 127.0.0.0/8 loopback.
            if (a == 127) return false;
            // 169.254.0.0/16 link-local (cloud metadata endpoints live here).
            if (a == 169 && b == 254) return false;
            // 172.16.0.0/12 private.
            if (a == 172 && b >= 16 && b <= 31) return false;
            // 192.0.0.0/24 protocol assignments, 192.0.2.0/24 TEST-NET-1.
            if (a == 192 && b == 0 && (c == 0 || c == 2)) return false;
            // 192.168.0.0/16 private.
            if (a == 192 && b == 168) return false;
            // 198.18.0.0/15 benchmarking, 198.51.100.0/24 TEST-NET-2.
            if (a == 198 && (b == 18 || b == 19 || (b == 51 && c == 100))) return false;
            // 203.0.113.0/24 TEST-NET-3.
            if (a == 203 && b == 0 && c == 113) return false;
            // 224.0.0.0/4 multicast, 240.0.0.0/4 reserved.
            if (a >= 224) return false;
            return true;
        }
    }
}
