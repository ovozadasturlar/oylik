using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Oylik.Server;

/// <summary>
/// B4 (1e): X-Forwarded-For/Proto faqat ishonchli proksidan (<c>Oylik:TrustedProxies</c> — IP yoki CIDR, vergul/nuqtali vergul/bo'shliq
/// bilan). Sukut — bo'sh: sarlavhalar e'tiborsiz (aks holda har kim soxta XFF bilan IP limitlarini — login, ro'yxat, juftlash — aylanardi).
/// docker-proxy / cloudflared / Caddy ortida: o'sha proksi manzili (masalan konteyner tarmog'i shlyuzi) yoziladi — shunda limitlar
/// haqiqiy mijoz IP'si bo'yicha ishlaydi.
/// </summary>
public static class TrustedProxies
{
    public const string Setting = "Oylik:TrustedProxies";

    /// <summary>Ro'yxatni o'qiydi; noto'g'ri yozuv — ishga tushishda xato (jim e'tiborsiz qoldirilmaydi).</summary>
    public static IReadOnlyList<System.Net.IPNetwork> Parse(string? value)
    {
        var networks = new List<System.Net.IPNetwork>();
        foreach (var item in (value ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (System.Net.IPNetwork.TryParse(item, out var network))
                networks.Add(network);
            else if (IPAddress.TryParse(item, out var address))
                networks.Add(new System.Net.IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
            else
                throw new InvalidOperationException($"{Setting}: noto'g'ri yozuv «{item}» — IP (192.0.2.10) yoki CIDR (172.16.0.0/12) kutiladi.");
        }
        return networks;
    }

    /// <summary>
    /// Xavfli yozuvlar (ishga tushishda logga): Docker shlyuziga o'xshash manzil (172.16/12 ichida oxiri .1, Docker Desktop 192.168.65.x)
    /// yoki keng diapazon (IPv4 /16 dan keng, IPv6 /64 dan keng) — LAN'dagi har xost XFF'ni soxtalashtira oladi.
    /// </summary>
    public static IEnumerable<string> Warnings(IReadOnlyList<System.Net.IPNetwork> networks)
    {
        foreach (var n in networks)
        {
            var ipv4 = n.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
            if (n.PrefixLength < (ipv4 ? 16 : 64))
                yield return $"{n}: keng diapazon — undagi har qanday xost X-Forwarded-For'ni soxtalashtira oladi; faqat proksi konteynerining aniq IP'sini yozing.";
            else if (ipv4 && IsDockerGatewayLike(n))
                yield return $"{n}: Docker shlyuziga o'xshaydi — published portga LAN'dan kelgan ulanishlar ham shu IP'dan ko'rinadi (XFF soxtalashtiriladi). Bo'sh qoldiring yoki proksi konteynerining aniq IP'sini yozing.";
        }
    }

    private static readonly System.Net.IPNetwork DockerBridges = System.Net.IPNetwork.Parse("172.16.0.0/12");
    private static readonly System.Net.IPNetwork DockerDesktop = System.Net.IPNetwork.Parse("192.168.65.0/24");

    private static bool IsDockerGatewayLike(System.Net.IPNetwork n)
    {
        if (n.PrefixLength < 32)
            return DockerBridges.Contains(n.BaseAddress) || DockerDesktop.Contains(n.BaseAddress); // shlyuzni o'z ichiga olgan tarmoq
        var bytes = n.BaseAddress.GetAddressBytes();
        return (DockerBridges.Contains(n.BaseAddress) && bytes[3] == 1) || DockerDesktop.Contains(n.BaseAddress);
    }

    public static void Configure(ForwardedHeadersOptions options, IReadOnlyList<System.Net.IPNetwork> networks)
    {
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear(); // sukutdagi loopback ham — faqat aniq yozilganlar
        options.ForwardedHeaders = networks.Count == 0
            ? ForwardedHeaders.None
            : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        foreach (var network in networks)
            options.KnownIPNetworks.Add(network);
    }
}
