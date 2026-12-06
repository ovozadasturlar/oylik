using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests;

/// <summary>
/// B4 (1d): ro'yxat kaliti bilan yo'llar (POST /api/installations, admin/bootstrap) — IP bo'yicha 5/daq va jami cheklov (429);
/// ro'yxat kaliti 32 belgidan qisqa bo'lsa ro'yxat yopiq (to'g'ri kalit bilan ham 403).
/// </summary>
public sealed class RegistrationLimitTests
{
    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string key) =>
        client.PostAsJsonAsync(Api.Routes.Installations, new RegisterInstallationRequest("Sinov korxona", key, Guid.NewGuid()), Api.Json);

    private static Task<HttpResponseMessage> BootstrapAsync(HttpClient client, string key) =>
        client.PostAsJsonAsync(ApiV2.Routes.AdminBootstrap, new BootstrapAdminRequest(key, Guid.NewGuid()), Api.Json);

    [Fact]
    public async Task Sixth_registration_attempt_from_one_ip_within_a_minute_is_429_for_both_routes()
    {
        using var server = new TestServer { DefaultRegistrationLimits = true };
        var client = server.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            statuses.Add((await RegisterAsync(client, "xato-kalit")).StatusCode);
        statuses.Add((await RegisterAsync(client, TestServer.RegistrationKey)).StatusCode);
        statuses.Should().Equal(Enumerable.Repeat(HttpStatusCode.Forbidden, 4).Append(HttpStatusCode.OK), "5 ta urinish — limit ichida");

        (await RegisterAsync(client, TestServer.RegistrationKey)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "6-urinish, to'g'ri kalit bilan ham");
        (await BootstrapAsync(client, TestServer.RegistrationKey)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            "bootstrap shu IP hisobida — ro'yxat kalitini u orqali ham taxmin qilib bo'lmaydi");
    }

    [Fact]
    public async Task Global_limit_stops_registration_attempts_across_all_ips()
    {
        using var server = new TestServer
        {
            ExtraServices = s => s.PostConfigure<ServerOptions>(o => o.RegistrationGlobalPermitsPerMinute = 3),
        };
        var client = server.CreateClient();

        (await RegisterAsync(client, "xato-kalit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await BootstrapAsync(client, "xato-kalit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RegisterAsync(client, TestServer.RegistrationKey)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RegisterAsync(client, TestServer.RegistrationKey)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "IP limiti baland — jami limit");
        (await BootstrapAsync(client, "xato-kalit")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(31, HttpStatusCode.Forbidden)]
    [InlineData(32, HttpStatusCode.OK)]
    public async Task Registration_key_shorter_than_32_characters_closes_registration(int length, HttpStatusCode expected)
    {
        var key = new string('k', length);
        using var server = new TestServer { RegistrationKeySetting = key };

        (await RegisterAsync(server.CreateClient(), key)).StatusCode.Should().Be(expected);
    }
}
