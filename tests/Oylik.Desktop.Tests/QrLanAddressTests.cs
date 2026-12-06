using System.Net;
using System.Net.NetworkInformation;
using Oylik.Client.Connection;

namespace Oylik.Desktop.Tests;

/// <summary>Bosqich 4 #3: telefon QR'ida localhost o'rniga LAN IPv4 (loopback/virtual/VPN emas).</summary>
public sealed class QrLanAddressTests
{
    private static NetInterface Nic(string name, string ip, bool gateway = false, bool up = true,
        NetworkInterfaceType type = NetworkInterfaceType.Ethernet, string? description = null) =>
        new(name, description ?? name, type, up, [IPAddress.Parse(ip)], gateway);

    private static readonly NetInterface[] Typical =
    [
        Nic("Loopback Pseudo-Interface 1", "127.0.0.1", type: NetworkInterfaceType.Loopback),
        Nic("Tailscale", "100.101.102.103", gateway: true, type: NetworkInterfaceType.Unknown),
        Nic("vEthernet (WSL)", "172.20.0.1"),
        Nic("Ethernet 3", "192.168.56.1", description: "VirtualBox Host-Only Ethernet Adapter"),
        Nic("Wi-Fi", "169.254.10.20", up: false),
        Nic("Ethernet", "192.168.1.20", gateway: true),
    ];

    [Fact]
    public void Picks_the_real_lan_ipv4_and_skips_loopback_virtual_vpn_and_link_local() =>
        LanAddress.Pick(Typical).Should().Be(IPAddress.Parse("192.168.1.20"));

    [Fact]
    public void Prefers_192_168_then_10_then_172_16_and_the_default_route_among_equals()
    {
        LanAddress.Pick([Nic("A", "172.16.5.5", gateway: true), Nic("B", "10.0.0.7"), Nic("C", "192.168.0.9")])
            .Should().Be(IPAddress.Parse("192.168.0.9"));
        LanAddress.Pick([Nic("A", "172.16.5.5", gateway: true), Nic("B", "10.0.0.7")])
            .Should().Be(IPAddress.Parse("10.0.0.7"));
        LanAddress.Pick([Nic("Wi-Fi", "192.168.43.2"), Nic("Ethernet", "192.168.1.20", gateway: true)])
            .Should().Be(IPAddress.Parse("192.168.1.20"), "bir nechta — default-route interfeysi");
        LanAddress.Pick([Nic("Loopback", "127.0.0.1", type: NetworkInterfaceType.Loopback)]).Should().BeNull();
    }

    [Theory]
    [InlineData("http://localhost:8080", "http://192.168.1.20:8080")]
    [InlineData("http://127.0.0.1:5000", "http://192.168.1.20:5000")]
    [InlineData("http://[::1]:8080", "http://192.168.1.20:8080")]
    [InlineData("http://192.168.1.19:5000", "http://192.168.1.19:5000")]
    public void Loopback_host_is_replaced_for_the_phone(string local, string expected) =>
        LanAddress.ForPhone(local, Typical).Should().Be(expected);

    [Fact]
    public void Qr_payload_uses_the_lan_address_and_falls_back_to_global_only()
    {
        var id = Guid.NewGuid();
        var both = LanAddress.PhoneQr("http://localhost:8080", "https://oylik.example.uz", id, "123456", Typical);
        both.Server.Should().Be("https://oylik.example.uz");
        both.LocalServer.Should().Be("http://192.168.1.20:8080");

        var localOnly = LanAddress.PhoneQr("http://localhost:8080", null, id, "123456", Typical);
        localOnly.Server.Should().Be("http://192.168.1.20:8080");
        localOnly.LocalServer.Should().BeNull();

        var noLan = LanAddress.PhoneQr("http://localhost:8080", "https://oylik.example.uz", id, "123456", []);
        noLan.Server.Should().Be("https://oylik.example.uz");
        noLan.LocalServer.Should().BeNull("LAN IP topilmadi — faqat global (telefonga localhost berilmaydi)");
    }
}
