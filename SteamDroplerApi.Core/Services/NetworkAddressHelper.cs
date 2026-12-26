using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SteamDroplerApi.Core.Services;

public static class NetworkAddressHelper
{
    private const string DefaultScheme = "http";
    private const int DefaultPort = 7832;

    public static (string LocalUrl, string? LanUrl) GetWebUiUrls()
    {
        var (scheme, host, port) = ResolveBinding();

        var isWildcard = string.IsNullOrEmpty(host) || host is "0.0.0.0" or "*" or "+" or "::" or "[::]";
        var localHost = isWildcard ? "localhost" : host;
        var localUrl = $"{scheme}://{localHost}:{port}";

        string? lanUrl = null;
        if (isWildcard)
        {
            var lanIp = GetPrimaryLanIpv4();
            if (!string.IsNullOrEmpty(lanIp))
            {
                lanUrl = $"{scheme}://{lanIp}:{port}";
            }
        }

        return (localUrl, lanUrl);
    }

    public static string FormatWebUiUrls()
    {
        var (localUrl, lanUrl) = GetWebUiUrls();
        return string.IsNullOrEmpty(lanUrl) ? localUrl : $"{localUrl} | LAN: {lanUrl}";
    }

    private static (string Scheme, string Host, int Port) ResolveBinding()
    {
        var envUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        if (!string.IsNullOrWhiteSpace(envUrls))
        {
            var first = envUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
            {
                var normalized = first.Replace("://*:", "://0.0.0.0:").Replace("://+:", "://0.0.0.0:");
                if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
                {
                    return (uri.Scheme, uri.Host, uri.Port > 0 ? uri.Port : DefaultPort);
                }
            }
        }

        return (DefaultScheme, "0.0.0.0", DefaultPort);
    }

    private static string? GetPrimaryLanIpv4()
    {
        try
        {
            var candidates = new List<(IPAddress Address, int Score)>();

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                var hasIpv4Gateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                var nameLower = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                var isVirtual = nameLower.Contains("virtual") ||
                                nameLower.Contains("vethernet") ||
                                nameLower.Contains("hyper-v") ||
                                nameLower.Contains("vmware") ||
                                nameLower.Contains("vbox") ||
                                nameLower.Contains("docker") ||
                                nameLower.Contains("wsl") ||
                                nameLower.Contains("tailscale") ||
                                nameLower.Contains("zerotier") ||
                                nameLower.Contains("hamachi") ||
                                nameLower.Contains("loopback");

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(uni.Address))
                    {
                        continue;
                    }

                    var bytes = uni.Address.GetAddressBytes();
                    // Skip link-local 169.254.x.x
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        continue;
                    }

                    var score = 0;
                    if (hasIpv4Gateway) score += 100;
                    if (!isVirtual) score += 50;
                    if (IsPrivateLan(bytes)) score += 20;
                    if (bytes[0] == 192 && bytes[1] == 168) score += 10;

                    candidates.Add((uni.Address, score));
                }
            }

            if (candidates.Count > 0)
            {
                return candidates.OrderByDescending(c => c.Score).First().Address.ToString();
            }
        }
        catch
        {
        }

        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
            {
                return ep.Address.ToString();
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool IsPrivateLan(byte[] b)
    {
        return b[0] == 10 ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168);
    }
}
