using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Xunit;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (1b): desktop kaliti yolg'iz (sessiyasiz, rolsiz) boshqaruv yo'llarini chaqirolmaydi — telefon juftlash, join kodi, qurilmalar
/// (ro'yxat/uzish), v1 yuz (GET/PUT), v1 terminal buyruqlari va holati: kalit sessiyasiz → 401, Rahbar/Qorovul → 403, Buxgalter/Admin → ruxsat.
/// A1 (0.3.5): kompyuter va agent ulanish kodi — faqat Admin (Buxgalter → 403); telefon kodi va qurilmalar — Buxgalter ham.
/// Agent kaliti o'ziga keraklisini (yuz, buyruqlar navbati) sessiyasiz oladi. Eski sinxron yoqiq bo'lsa ham (o'tish davri) shunday.
/// </summary>
public sealed class DesktopKeyGateTests : IAsyncLifetime
{
    private readonly TestServer _server = new(legacyDesktopSync: true);
    private HttpClient _key = null!;
    private Guid _installation;
    private string _apiKey = "";
    private Guid _phoneId;
    private HttpClient _admin = null!;
    private readonly Guid _employee = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        var (desktop, installation, apiKey, password) = await _server.RegisterV2Async();
        (_key, _installation, _apiKey) = (desktop, installation, apiKey);
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        _admin = admin;
        foreach (var (login, role) in new[] { ("bux", UserRole.Buxgalter), ("rahbar", UserRole.Rahbar), ("qorovul", UserRole.Qorovul) })
            (await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest(login, "Sinov " + login, role, "parol-1234"), Api.Json))
                .EnsureSuccessStatusCode();
        await TestServer.PutEmployeesAsync(desktop, new EmployeeDto(_employee, "Sinov Xodim", null, true, _server.Clock.GetUtcNow(), TabelNo: "1"));
        (_, _phoneId) = await _server.PairAsync(desktop, installation);
    }

    public Task DisposeAsync()
    {
        _server.Dispose();
        return Task.CompletedTask;
    }

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 0xFF, 0xD9];

    /// <summary>Boshqaruv yo'llari (deactivate — oxirida, alohida).</summary>
    private IEnumerable<(string Name, Func<HttpClient, Task<HttpResponseMessage>> Call)> Routes() =>
    [
        ("pairing-codes", c => c.PostAsync(Api.Routes.PairingCodes(_installation), null)),
        ("devices", c => c.GetAsync(Api.Routes.Devices)),
        ("face PUT", c => c.PutAsJsonAsync($"/api/employees/{_employee}/face",
            new EmployeeFaceDto(_employee, Convert.ToBase64String(Jpeg), _server.Clock.GetUtcNow()), Api.Json)),
        ("face GET", c => c.GetAsync($"/api/employees/{_employee}/face")), // PUT'dan keyin — yuz bor
        ("terminal commands POST", c => c.PostAsJsonAsync(Api.Routes.TerminalCommands, new CreateTerminalCommandRequest(TerminalCommandType.PushAll), Api.Json)),
        ("terminal commands GET", c => c.GetAsync(Api.Routes.TerminalCommands)),
        ("terminal status GET", c => c.GetAsync(Api.Routes.TerminalStatus)),
    ];

    private async Task<HttpClient> UserAsync(string login, string password = "parol-1234")
    {
        var (client, _) = await _server.LoginV2Async(_apiKey, login, password);
        return client;
    }

    [Fact]
    public async Task Desktop_key_needs_a_session_and_a_writer_role_for_device_management()
    {
        var rahbar = await UserAsync("rahbar");
        var qorovul = await UserAsync("qorovul");
        var bux = await UserAsync("bux");

        foreach (var (name, call) in Routes())
        {
            var anon = await call(_key);
            anon.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{name}: kalit sessiyasiz");
            (await anon.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(ProblemCodes.SessionExpired, name);
            (await call(rahbar)).StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{name}: Rahbar");
            (await call(qorovul)).StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{name}: Qorovul");
            var allowed = await call(bux);
            allowed.IsSuccessStatusCode.Should().BeTrue($"{name}: Buxgalter — {await allowed.Content.ReadAsStringAsync()}");
        }

        // Qurilmani uzish: kalit yolg'iz/Rahbar — telefon ishlayveradi; Buxgalter — uziladi
        var deactivate = Api.Routes.DeactivateDevice(_phoneId);
        (await _key.PostAsync(deactivate, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await rahbar.PostAsync(deactivate, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await bux.GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Should().Contain(d => d.Id == _phoneId && d.IsActive, "hali faol");
        (await bux.PostAsync(deactivate, null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>A1: kompyuter va agent ulanish kodi — faqat Admin; Buxgalter → 403 (NO_PERMISSION), telefon kodi esa ruxsat.</summary>
    [Fact]
    public async Task Join_codes_are_admin_only_but_phone_pairing_stays_for_the_accountant()
    {
        var bux = await UserAsync("bux");
        var rahbar = await UserAsync("rahbar");
        foreach (var kind in new[] { ClientKind.Desktop, ClientKind.Agent })
        {
            var denied = await bux.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(kind), Api.Json);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{kind}: Buxgalter");
            (await denied.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(ProblemCodes.NoPermission);
            (await rahbar.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(kind), Api.Json)).StatusCode
                .Should().Be(HttpStatusCode.Forbidden, $"{kind}: Rahbar");
            var ok = await _admin.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(kind), Api.Json);
            ok.StatusCode.Should().Be(HttpStatusCode.OK, $"{kind}: Admin");
            (await ok.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Kind.Should().Be(kind);
        }
        (await _key.PostAsync(Api.Routes.JoinCodes(_installation), null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "kalit sessiyasiz");
        (await bux.PostAsync(Api.Routes.PairingCodes(_installation), null)).StatusCode.Should().Be(HttpStatusCode.OK, "telefon kodi — Buxgalter ham");
        (await bux.GetAsync(Api.Routes.Devices)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Agent_key_keeps_its_own_routes_without_a_session_and_cannot_manage_devices()
    {
        var bux = await UserAsync("bux");
        var code = (await (await _admin.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json)).Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(_installation, code, "Agent", ClientKind.Agent), Api.Json);
        var agent = _server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey);

        (await agent.PutAsJsonAsync($"/api/employees/{_employee}/face",
            new EmployeeFaceDto(_employee, Convert.ToBase64String(Jpeg), _server.Clock.GetUtcNow()), Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await agent.GetAsync($"/api/employees/{_employee}/face")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await agent.GetAsync(ApiV2.Routes.TerminalCommands + "?pending=true")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await agent.PostAsync(Api.Routes.PairingCodes(_installation), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await agent.PostAsync(Api.Routes.JoinCodes(_installation), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await agent.GetAsync(Api.Routes.Devices)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Agent kaliti + (boshqa kalitniki) Bearer — baribir agent: sessiya unga desktop huquqi bermaydi
        agent.DefaultRequestHeaders.Authorization = bux.DefaultRequestHeaders.Authorization;
        (await agent.GetAsync(Api.Routes.Devices)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
