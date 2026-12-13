using System.Net;
using System.Net.Sockets;

namespace MovieTime.Core.Streaming;

/// <summary>Public web address policy shared by discovery, extraction handoff, and transfers.</summary>
public static class OnlineAddressPolicy
{
    public static bool TryParse(string? input, out Uri uri)
    {
        uri = null!;
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 8192 || value.Any(char.IsControl) ||
            value.Contains('\\') || !Uri.TryCreate(value, UriKind.Absolute, out var parsed) || !IsWebAddress(parsed))
            return false;
        uri = parsed;
        return true;
    }

    public static bool IsWebAddress(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true } || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length != 0 || uri.IsLoopback || !uri.IsDefaultPort || uri.AbsoluteUri.Length > 8192)
            return false;
        var host = uri.IdnHost.TrimEnd('.').Trim('[', ']');
        return IPAddress.TryParse(host, out var ip) ? IsPublicAddress(ip) :
            uri.HostNameType == UriHostNameType.Dns && host.Contains('.') &&
            !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
    }

    public static void Validate(Uri uri)
    {
        if (!IsWebAddress(uri))
            throw new ArgumentException("Enter a public HTTP or HTTPS URL without embedded credentials or a custom port.", nameof(uri));
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return b[0] is > 0 and < 224 and not (10 or 127) &&
                !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
                !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
                !(b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2) || (b[1] == 88 && b[2] == 99))) &&
                !(b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100)) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        // Allow global unicast, excluding transition and special-purpose blocks.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
            (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02) &&
            !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8))) &&
            !(b[0] == 0x3f && b[1] == 0xff);
    }

    internal static async Task<IPAddress[]> ResolvePublicAsync(string host, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(host.Trim('[', ']'), cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new OnlineStreamException(OnlineStreamError.Dns);
        if (addresses.Any(address => !IsPublicAddress(address)))
            throw new OnlineStreamException(OnlineStreamError.RestrictedAddress);
        return addresses;
    }
}
