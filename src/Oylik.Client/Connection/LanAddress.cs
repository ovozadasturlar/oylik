using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Oylik.Client.Connection;

/// <summary>Tarmoq interfeysi — <see cref="LanAddress.Pick"/> uchun (testlarda qo'lda yasaladi).</summary>
public sealed record NetInterface(
    string Name,
    string Description,
    NetworkInterfaceType Type,
    bool IsUp,
    IReadOnlyList<IPAddress> Addresses,
    bool HasGateway);

/// <summary>
/// Bosqich 4 #3: telefon QR'ida <c>localhost</c> o'rniga kompyuterning lokal tarmoqdagi IPv4 manzili. Bazadagi sozlama
/// o'zgarmaydi — desktop o'zi localhost orqali ishlayveradi, faqat telefonga beriladigan manzil almashtiriladi.
/// </summary>
public static class LanAddress
{
    /// <summary>Virtual/VPN adapterlar — telefon ular orqali kompyuterga yetolmaydi.</summary>
    private static readonly string[] VirtualMarkers =
    [
        "tailscale", "virtualbox", "vmware", "hyper-v", "vethernet", "wsl", "docker", "tap-", "tap ", "wireguard",
        "zerotier", "npcap", "loopback", "bluetooth", "vpn", "teredo", "isatap",
    ];

    /// <summary>Manzil xosti — shu kompyuterning o'zi (telefon uchun ma'nosiz).</summary>
    public static bool IsLoopbackHost(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Telefon ulash QR'i (eski format — telefon o'qiydi): Server — global (faqat lokal bo'lsa — lokal);
    /// LocalServer — ikkalasi bo'lsa lokal (localhost o'rniga LAN IPv4; eski telefon faqat Server'ni o'qiydi).
    /// </summary>
    public static Contracts.PairingQrPayload PhoneQr(string? localUrl, string? globalUrl, Guid installationId, string code, IEnumerable<NetInterface> interfaces)
    {
        var local = localUrl is null ? null : ForPhone(localUrl, interfaces) ?? (globalUrl is null ? localUrl : null);
        var both = local is not null && globalUrl is not null;
        return new Contracts.PairingQrPayload(globalUrl ?? local!, installationId, code, both ? local : null);
    }

    /// <summary>
    /// Telefon uchun lokal manzil: xost loopback bo'lsa — LAN IPv4 bilan almashtiriladi (port/yo'l saqlanadi); topilmasa — null.
    /// Loopback bo'lmasa — o'zgarishsiz.
    /// </summary>
    public static string? ForPhone(string? localUrl, IEnumerable<NetInterface> interfaces)
    {
        if (localUrl is null || !IsLoopbackHost(localUrl))
            return localUrl;
        if (Pick(interfaces) is not { } ip)
            return null;
        var builder = new UriBuilder(localUrl) { Host = ip.ToString() };
        return ServerClient.NormalizeUrl(builder.Uri.ToString());
    }

    /// <summary>
    /// UP, loopback/virtual/VPN emas interfeyslardagi IPv4 (169.254 va 100.64/10 — Tailscale/CGNAT — emas). Ustunlik:
    /// xususiy tarmoq (192.168 → 10 → 172.16–31), so'ng default-route (shlyuzi bor) interfeys.
    /// </summary>
    public static IPAddress? Pick(IEnumerable<NetInterface> interfaces) =>
        interfaces
            .Where(i => i.IsUp && i.Type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) && !IsVirtual(i))
            .SelectMany(i => i.Addresses.Where(IsUsableIPv4).Select(a => (Address: a, i.HasGateway)))
            .OrderBy(x => PrivateRank(x.Address))
            .ThenByDescending(x => x.HasGateway)
            .Select(x => x.Address)
            .FirstOrDefault();

    /// <summary>
    /// 6.1 qidiruv: shlyuzi bor, UP, virtual/VPN bo'lmagan adapterlarning FAQAT xususiy IPv4 manzillari (10/8, 172.16/12,
    /// 192.168/16) — har biri uchun /24 tarmoq boshi (x.y.z.0), takrorsiz.
    /// </summary>
    public static IReadOnlyList<IPAddress> DiscoverySubnets(IEnumerable<NetInterface> interfaces) =>
        interfaces
            .Where(i => i.IsUp && i.HasGateway && i.Type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) && !IsVirtual(i))
            .SelectMany(i => i.Addresses.Where(a => IsUsableIPv4(a) && IsPrivate(a)))
            .Select(a => { var b = a.GetAddressBytes(); return new IPAddress([b[0], b[1], b[2], 0]); })
            .DistinctBy(a => a.ToString())
            .ToList();

    /// <summary>RFC 1918: 10/8, 172.16/12, 192.168/16.</summary>
    public static bool IsPrivate(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>Shu kompyuterning interfeyslari.</summary>
    public static IReadOnlyList<NetInterface> Current()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Select(n =>
            {
                var props = n.GetIPProperties();
                return new NetInterface(n.Name, n.Description, n.NetworkInterfaceType, n.OperationalStatus == OperationalStatus.Up,
                    props.UnicastAddresses.Select(u => u.Address).ToList(),
                    props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)));
            }).ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static bool IsVirtual(NetInterface i)
    {
        var text = $"{i.Name} {i.Description}".ToLowerInvariant();
        return VirtualMarkers.Any(text.Contains);
    }

    private static bool IsUsableIPv4(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a))
            return false;
        var b = a.GetAddressBytes();
        return !(b[0] == 169 && b[1] == 254) && !(b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    private static int PrivateRank(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 192 && b[1] == 168 ? 0
            : b[0] == 10 ? 1
            : b[0] == 172 && b[1] is >= 16 and <= 31 ? 2
            : 3;
    }
}
