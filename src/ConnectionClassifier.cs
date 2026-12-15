using System.Net;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

// Estimate the network from the address Jellyfin recorded. Never probe the client.
internal static class ConnectionClassifier
{
    private static readonly IPNetwork TailnetV4 = IPNetwork.Parse("100.64.0.0/10");
    private static readonly IPNetwork TailnetV6 = IPNetwork.Parse("fd7a:115c:a1e0::/48");
    private static readonly IPNetwork[] Local =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10")
    ];

    public static string Classify(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "Unknown";
        if (!IPAddress.TryParse(endpoint, out var ip))
        {
            if (!IPEndPoint.TryParse(endpoint, out var remote)) return "Unknown";
            ip = remote.Address;
        }
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return "Unknown";

        // The Tailscale IPv6 prefix is inside the broader unique-local range.
        if (TailnetV4.Contains(ip) || TailnetV6.Contains(ip)) return "Tailscale";
        if (IPAddress.IsLoopback(ip)) return "Local Network";
        foreach (var network in Local)
            if (network.Contains(ip)) return "Local Network";
        return "Direct";
    }
}
