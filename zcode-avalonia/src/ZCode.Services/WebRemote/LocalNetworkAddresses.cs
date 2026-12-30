using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ZCode.Domain.Models;

namespace ZCode.Services.WebRemote;

/// <summary>
/// Purely local network-interface inspection (zero outbound packets, zero DNS queries).
/// Classifies IPv4 addresses strictly via standard CIDR math:
/// <list type="bullet">
/// <item>Loopback: <c>127.0.0.0/8</c></item>
/// <item>Tailscale CGNAT (RFC 6598): <c>100.64.0.0/10</c></item>
/// <item>Private LAN (RFC 1918): <c>10.0.0.0/8</c>, <c>172.16.0.0/12</c>, <c>192.168.0.0/16</c></item>
/// </list>
/// </summary>
public static class LocalNetworkAddresses
{
    public sealed record DiscoveredAddresses(
        IReadOnlyList<IPAddress> TailscaleIpv4,
        IReadOnlyList<IPAddress> LanIpv4);

    /// <summary>True when <paramref name="address"/> is an IPv4 address in RFC 6598 (<c>100.64.0.0/10</c>).</summary>
    public static bool IsTailscaleCgnatIpv4(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var written) || written != 4) return false;
        return bytes[0] == 100 && (bytes[1] & 0xC0) == 64;
    }

    /// <summary>True when <paramref name="address"/> is a private RFC 1918 IPv4 address.</summary>
    public static bool IsPrivateLanIpv4(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var written) || written != 4) return false;

        // 10.0.0.0/8
        if (bytes[0] == 10) return true;
        // 172.16.0.0/12
        if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true;
        // 192.168.0.0/16
        if (bytes[0] == 192 && bytes[1] == 168) return true;
        return false;
    }

    /// <summary>Enumerate operational local IPv4 addresses without sending any network traffic.</summary>
    public static IReadOnlyList<IPAddress> EnumerateLocalIpv4Addresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                foreach (var unicast in props.UnicastAddresses)
                {
                    var ip = unicast.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ip)) continue;
                    if (!list.Contains(ip)) list.Add(ip);
                }
            }
        }
        catch
        {
            // Resilient on restricted/sandboxed hosts: fall back to loopback-only discovery.
        }

        return list;
    }

    public static DiscoveredAddresses Discover(Func<IEnumerable<IPAddress>>? addressProvider = null)
    {
        var provider = addressProvider ?? EnumerateLocalIpv4Addresses;
        var tailscale = new List<IPAddress>();
        var lan = new List<IPAddress>();

        foreach (var ip in provider())
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
            if (IPAddress.IsLoopback(ip)) continue;

            if (IsTailscaleCgnatIpv4(ip))
            {
                if (!tailscale.Contains(ip)) tailscale.Add(ip);
            }
            else if (IsPrivateLanIpv4(ip))
            {
                if (!lan.Contains(ip)) lan.Add(ip);
            }
        }

        return new DiscoveredAddresses(tailscale, lan);
    }

    /// <summary>Resolve the socket bind IP for the selected bind mode.</summary>
    public static bool TryResolveBindAddress(
        WebRemoteBindMode mode,
        out IPAddress? bindAddress,
        out string? error,
        Func<IEnumerable<IPAddress>>? addressProvider = null)
    {
        error = null;
        switch (mode)
        {
            case WebRemoteBindMode.Loopback:
                bindAddress = IPAddress.Loopback;
                return true;

            case WebRemoteBindMode.LanAll:
                bindAddress = IPAddress.Any;
                return true;

            case WebRemoteBindMode.Tailscale:
            {
                var discovered = Discover(addressProvider);
                if (discovered.TailscaleIpv4.Count == 0)
                {
                    bindAddress = null;
                    error = "未检测到本机 Tailscale IPv4 地址 (100.64.0.0/10)，请确认 Tailscale 已启动，或切换为「仅本机」/「局域网与 Tailscale」模式。";
                    return false;
                }

                bindAddress = discovered.TailscaleIpv4[0];
                return true;
            }

            default:
                bindAddress = IPAddress.Loopback;
                return true;
        }
    }

    /// <summary>Build human-friendly local access &amp; pairing URLs for the UI.</summary>
    public static IReadOnlyList<WebRemoteEndpointInfo> BuildReachableEndpoints(
        WebRemoteBindMode mode,
        IPAddress? boundAddress,
        int port,
        string? accessToken,
        Func<IEnumerable<IPAddress>>? addressProvider = null)
    {
        if (port is < 1 or > 65535) return [];

        var results = new List<WebRemoteEndpointInfo>();
        var portText = port.ToString(CultureInfo.InvariantCulture);
        var encodedToken = string.IsNullOrWhiteSpace(accessToken) ? null : Uri.EscapeDataString(accessToken);

        void AddEndpoint(string label, string kind, IPAddress ip)
        {
            var ipStr = ip.ToString();
            if (results.Any(r => string.Equals(r.IpAddress, ipStr, StringComparison.Ordinal))) return;
            var url = $"http://{ipStr}:{portText}/";
            var pairing = encodedToken is null ? url : $"{url}?token={encodedToken}";
            results.Add(new WebRemoteEndpointInfo(label, kind, url, pairing, ipStr));
        }

        if (mode == WebRemoteBindMode.Loopback)
        {
            AddEndpoint("本机 Loopback", "loopback", IPAddress.Loopback);
            return results;
        }

        var discovered = Discover(addressProvider);

        if (mode == WebRemoteBindMode.Tailscale)
        {
            if (boundAddress is not null && !boundAddress.Equals(IPAddress.Any))
            {
                AddEndpoint("Tailscale", "tailscale", boundAddress);
            }
            else
            {
                foreach (var ts in discovered.TailscaleIpv4)
                {
                    AddEndpoint("Tailscale", "tailscale", ts);
                }
            }
            return results;
        }

        // LanAll (0.0.0.0): surface Tailscale first, then LAN, then loopback.
        foreach (var ts in discovered.TailscaleIpv4)
        {
            AddEndpoint("Tailscale", "tailscale", ts);
        }

        foreach (var lan in discovered.LanIpv4)
        {
            AddEndpoint("局域网 LAN", "lan", lan);
        }

        AddEndpoint("本机 Loopback", "loopback", IPAddress.Loopback);
        return results;
    }
}
