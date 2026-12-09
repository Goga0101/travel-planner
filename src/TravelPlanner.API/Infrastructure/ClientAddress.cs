using System.Net;
using System.Net.Sockets;

namespace TravelPlanner.API.Infrastructure;

/// <summary>
/// The caller's address. The public site reaches the API through a Cloudflare tunnel (cloudflared → localhost), so every
/// visitor's connection comes from loopback; there the visitor's address is taken from the CF-Connecting-IP header that
/// Cloudflare sets. The header is trusted only on loopback connections, so a direct caller cannot spoof it.
/// </summary>
public static class ClientAddress
{
    public const string CloudflareIpHeader = "CF-Connecting-IP";
    public const string CloudflareRayHeader = "CF-Ray";

    public static IPAddress? Resolve(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && IsLoopback(remote) &&
            IPAddress.TryParse(context.Request.Headers[CloudflareIpHeader].FirstOrDefault()?.Trim(), out var visitor))
            return visitor;
        return remote;
    }

    /// <summary>A rate-limit partition key: the resolved caller address, or "unknown".</summary>
    public static string Key(HttpContext context) => Resolve(context)?.ToString() ?? "unknown";

    /// <summary>True when the request came through Cloudflare (it carries Cloudflare's headers).</summary>
    public static bool ViaCloudflare(HttpContext context) =>
        context.Request.Headers.ContainsKey(CloudflareIpHeader) || context.Request.Headers.ContainsKey(CloudflareRayHeader);

    /// <summary>A direct local request: from loopback and not forwarded by the Cloudflare tunnel.</summary>
    public static bool IsDirectLocal(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        return remote is not null && IsLoopback(remote) && !ViaCloudflare(context);
    }

    public static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    /// <summary>Loopback, private, link-local or carrier-grade NAT addresses, which say nothing about the visitor's location.</summary>
    public static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) ||
               (b[0] == 100 && b[1] is >= 64 and <= 127);
    }
}
