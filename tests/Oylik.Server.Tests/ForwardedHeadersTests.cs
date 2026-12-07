using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests;

/// <summary>
/// B4 (1e): X-Forwarded-For faqat <c>Oylik:TrustedProxies</c> dagi proksidan. Sukut — ishonilmaydi: soxta XFF bilan login limitini
/// (IP bo'yicha) aylanib bo'lmaydi. Ishonchli proksi ortida limit haqiqiy mijoz IP'si bo'yicha (bir mijoz to'lsa, boshqasi ishlaydi).
/// </summary>
public sealed class ForwardedHeadersTests
{
    /// <summary>TestServer'da ulanish IP'si yo'q — so'rov «shu manzildan» kelgandek (pipeline boshida, ForwardedHeaders'dan oldin).</summary>
    private sealed class RemoteIp(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                http.Connection.RemoteIpAddress = address;
                return nextMiddleware(http);
            });
            next(app);
        };
    }

    private static TestServer Server(string remoteIp, string? trustedProxies = null) => new()
    {
        ExtraServices = s => s.AddSingleton<IStartupFilter>(new RemoteIp(IPAddress.Parse(remoteIp))),
        Settings = trustedProxies is null ? null : new Dictionary<string, string> { [TrustedProxies.Setting] = trustedProxies },
    };

    private static async Task<HttpStatusCode> LoginAsync(HttpClient client, string forwardedFor)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, ApiV2.Routes.Login)
        {
            Content = JsonContent.Create(new LoginRequest("admin", "xato-parol", "Test-PC"), options: Api.Json),
        };
        req.Headers.Add("X-Forwarded-For", forwardedFor);
        return (await client.SendAsync(req)).StatusCode;
    }

    private const int LoginPermits = Oylik.Server.V2.LoginThrottle.DefaultPermits; // B4 (1i): IP + login juftligi (bu yerda login doim «admin»)

    [Fact]
    public async Task Forged_x_forwarded_for_does_not_bypass_the_login_limit_by_default()
    {
        using var server = Server("192.0.2.50");
        var client = server.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i <= LoginPermits; i++)
            statuses.Add(await LoginAsync(client, $"198.51.100.{i + 1}")); // har urinishda «boshqa» IP
        statuses.Take(LoginPermits).Should().NotContain(HttpStatusCode.TooManyRequests);
        statuses.Last().Should().Be(HttpStatusCode.TooManyRequests, "XFF ishonchsiz — hamma urinish bitta (ulanish) IP hisobida");
    }

    [Fact]
    public async Task Behind_a_trusted_proxy_the_limit_follows_the_real_client_ip()
    {
        using var server = Server("10.9.0.1", trustedProxies: "192.0.2.1, 10.9.0.0/16");
        var client = server.CreateClient();

        for (var i = 0; i < LoginPermits; i++)
            (await LoginAsync(client, "198.51.100.7")).Should().NotBe(HttpStatusCode.TooManyRequests);
        (await LoginAsync(client, "198.51.100.7")).Should().Be(HttpStatusCode.TooManyRequests, "o'sha mijoz limitni to'ldirdi");
        (await LoginAsync(client, "198.51.100.8")).Should().NotBe(HttpStatusCode.TooManyRequests,
            "proksi ortidagi boshqa mijoz — o'z hisobi (hamma proksi IP'sida bitta bo'lmaydi)");
    }

    [Fact]
    public async Task Forwarded_header_from_an_address_outside_the_trusted_list_is_ignored()
    {
        using var server = Server("192.0.2.77", trustedProxies: "10.9.0.0/16");
        var client = server.CreateClient();

        for (var i = 0; i < LoginPermits; i++)
            await LoginAsync(client, $"198.51.100.{i + 1}");
        (await LoginAsync(client, "198.51.100.200")).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("192.0.2.10", 1)]
    [InlineData("172.16.0.0/12; 192.0.2.10 ,2001:db8::1", 3)]
    public void Trusted_proxies_list_is_parsed(string? value, int count) =>
        TrustedProxies.Parse(value).Should().HaveCount(count);

    /// <summary>Docker shlyuzi va keng diapazonlar — ogohlantiriladi (LAN xostlari ham shlyuz IP'sidan ko'rinadi); aniq konteyner IP'si — yo'q.</summary>
    [Theory]
    [InlineData("172.18.0.1", true)]
    [InlineData("172.17.0.1", true)]
    [InlineData("192.168.65.1", true)]
    [InlineData("172.16.0.0/12", true)]
    [InlineData("172.18.0.0/16", true)]
    [InlineData("10.0.0.0/8", true)]
    [InlineData("0.0.0.0/0", true)]
    [InlineData("::/0", true)]
    [InlineData("172.18.0.5", false)]
    [InlineData("192.0.2.10", false)]
    [InlineData("10.9.0.0/24", false)]
    [InlineData("2001:db8::10", false)]
    public void Docker_gateway_and_wide_ranges_are_warned_about(string value, bool warned) =>
        TrustedProxies.Warnings(TrustedProxies.Parse(value)).Any().Should().Be(warned);

    [Fact]
    public void Invalid_trusted_proxy_entry_fails_at_startup()
    {
        var act = () => TrustedProxies.Parse("192.0.2.10, proksi.example");
        act.Should().Throw<InvalidOperationException>().WithMessage("*proksi.example*");
    }
}
