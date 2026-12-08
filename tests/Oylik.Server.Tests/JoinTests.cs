using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;

namespace Oylik.Server.Tests;

/// <summary>Bosqich 3: ikkinchi mashina (zavod) mavjud o'rnatmaga ulanish kodi bilan ulanadi va o'z ApiKey'ini oladi.</summary>
public sealed class JoinTests : IDisposable
{
    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    private static async Task<T> Read<T>(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
    }

    private async Task<string> JoinCodeAsync(HttpClient desktop, Guid installationId) =>
        (await Read<JoinCodeResponse>(await (await _server.AdminAsync(desktop, installationId)).PostAsync(Api.Routes.JoinCodes(installationId), null))).Code;

    private Task<HttpResponseMessage> JoinAsync(Guid installationId, string code, string name = "2-zavod") =>
        _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(installationId, code, name), Api.Json);

    private HttpClient Desktop(string apiKey)
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        return client;
    }

    [Fact]
    public async Task Joined_machine_gets_its_own_key_and_a_monotonic_tabel_range()
    {
        var (main, installationId) = await _server.RegisterAsync();

        var code = await JoinCodeAsync(main, installationId);
        code.Should().MatchRegex("^[0-9]{6}$");
        var second = await Read<JoinInstallationResponse>(await JoinAsync(installationId, code));
        second.InstallationId.Should().Be(installationId);
        second.TabelBase.Should().Be(1_000_001);

        var third = await Read<JoinInstallationResponse>(await JoinAsync(installationId, await JoinCodeAsync(main, installationId), "3-zavod"));
        third.TabelBase.Should().Be(2_000_001);
        third.ApiKey.Should().NotBe(second.ApiKey);

        // Har kalit o'sha o'rnatmaga ishlaydi: 2-zavod yozgan xodimni asosiy mashina ko'radi (upsert-only — o'chmaydi).
        var olim = TestServer.Employee("Олим ака") with { TabelNo = "1000001" };
        await TestServer.PutEmployeesAsync(Desktop(second.ApiKey), olim);
        await TestServer.PutEmployeesAsync(main, TestServer.Employee("Санжар") with { TabelNo = "1" });
        var list = await Read<List<EmployeeDto>>(await Desktop(third.ApiKey).GetAsync(Api.Routes.Employees));
        list.Select(e => (e.FullName, e.TabelNo, e.IsActive)).Should().BeEquivalentTo([("Олим ака", "1000001", true), ("Санжар", "1", true)]);

        // 3-zavod kalitini o'chirsak ham sanagich kamaymaydi — keyingi ulanish yangi diapazon oladi.
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            db.ApiKeys.Remove(db.ApiKeys.Single(k => k.SiteIndex == 2));
            await db.SaveChangesAsync();
        }
        (await Desktop(third.ApiKey).GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var fourth = await Read<JoinInstallationResponse>(await JoinAsync(installationId, await JoinCodeAsync(main, installationId), "4-zavod"));
        fourth.TabelBase.Should().Be(3_000_001);
    }

    [Fact]
    public async Task Join_code_is_single_use_expires_and_is_bound_to_its_installation()
    {
        var (main, installationId) = await _server.RegisterAsync();
        var (_, otherId) = await _server.RegisterAsync("Boshqa");

        var code = await JoinCodeAsync(main, installationId);
        (await JoinAsync(installationId, code, name: " ")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "nom bo'sh");
        var foreign = await JoinAsync(otherId, code);
        foreign.StatusCode.Should().Be(HttpStatusCode.BadRequest, "kod boshqa o'rnatmaniki");
        (await foreign.Content.ReadFromJsonAsync<Contracts.V2.ProblemDto>(Api.Json))!.Code.Should().NotBe(Contracts.V2.ProblemCodes.JoinKindMismatch);
                (await JoinAsync(installationId, code)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JoinAsync(installationId, code)).StatusCode.Should().Be(HttpStatusCode.Conflict, "bir martalik");

        var stale = await JoinCodeAsync(main, installationId);
        _server.Clock.Advance(Api.PairingCodeLifetime + TimeSpan.FromSeconds(1));
        (await JoinAsync(installationId, stale)).StatusCode.Should().Be(HttpStatusCode.Gone);

    }

    [Fact]
    public async Task Phone_pairing_codes_and_join_codes_are_not_interchangeable()
    {
        var (main, installationId) = await _server.RegisterAsync();

        // Telefon kodi bilan desktop ApiKey olib bo'lmaydi.
        var phoneCode = await _server.PairingCodeAsync(main, installationId);
        (await JoinAsync(installationId, phoneCode)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Ulanish kodi bilan telefon bog'lab bo'lmaydi.
        var joinCode = await JoinCodeAsync(main, installationId);
        (await _server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, joinCode, "Qorovul-1"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// B4 (1c): kalit turini kodni YARATUVCHI belgilaydi — agent kodi bilan desktop kaliti (to'liq huquq) olinmaydi va aksincha;
    /// tur mos kelmasa kod ishlatilmaydi (to'g'ri mashina shu kod bilan ulanadi). Tanasiz (eski klient) — Desktop.
    /// </summary>
    [Fact]
    public async Task Join_kind_comes_from_the_code_not_from_the_joining_machine()
    {
        var (main, installationId) = await _server.RegisterAsync();
        var admin = await _server.AdminAsync(main);

        var agentCode = await Read<JoinCodeResponse>(await admin.PostAsJsonAsync(Api.Routes.JoinCodes(installationId),
            new CreateJoinCodeRequest(ClientKind.Agent), Api.Json));
        agentCode.Kind.Should().Be(ClientKind.Agent);
        var asDesktop = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(installationId, agentCode.Code, "begona", ClientKind.Desktop), Api.Json);
        asDesktop.StatusCode.Should().Be(HttpStatusCode.BadRequest, "agent kodi bilan desktop kaliti olinmaydi");
        (await asDesktop.Content.ReadFromJsonAsync<Contracts.V2.ProblemDto>(Api.Json))!.Code.Should().Be(Contracts.V2.ProblemCodes.JoinKindMismatch);
        // eski klient (JSON'da Kind yo'q) ham Desktop so'ragan hisoblanadi
        (await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new { installationId, code = agentCode.Code, name = "eski" }, Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var agent = await Read<JoinInstallationResponse>(await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(installationId, agentCode.Code, "Agent", ClientKind.Agent), Api.Json));
        agent.TabelBase.Should().Be(0, "kod ishlatilmagan edi — agent oldi");

        var desktopCode = await Read<JoinCodeResponse>(await admin.PostAsync(Api.Routes.JoinCodes(installationId), null));
        desktopCode.Kind.Should().Be(ClientKind.Desktop, "tanasiz — Desktop");
        var asAgent = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(installationId, desktopCode.Code, "Agent", ClientKind.Agent), Api.Json);
        asAgent.StatusCode.Should().Be(HttpStatusCode.BadRequest, "kompyuter kodi bilan agent kaliti ham olinmaydi");
        (await asAgent.Content.ReadFromJsonAsync<Contracts.V2.ProblemDto>(Api.Json))!.Code.Should().Be(Contracts.V2.ProblemCodes.JoinKindMismatch);
        (await Read<JoinInstallationResponse>(await JoinAsync(installationId, desktopCode.Code))).TabelBase.Should().BeGreaterThan(0);

        // Kalit turlari: bitta agent, bitta (yangi) desktop — begona tur yaratilmagan
        using var scope = _server.Services.CreateScope();
        var keys = await scope.ServiceProvider.GetRequiredService<ServerDb>().ApiKeys.AsNoTracking()
            .Where(k => k.InstallationId == installationId).Select(k => k.Kind).ToListAsync();
        keys.Should().BeEquivalentTo([ClientKind.Desktop, ClientKind.Agent, ClientKind.Desktop]);
    }

    [Fact]
    public async Task Only_the_installations_desktop_can_create_join_codes()
    {
        var (main, installationId) = await _server.RegisterAsync();
        var (other, otherId) = await _server.RegisterAsync("Boshqa");
        var (phone, _) = await _server.PairAsync(main, installationId);

        (await _server.CreateClient().PostAsync(Api.Routes.JoinCodes(installationId), null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await phone.PostAsync(Api.Routes.JoinCodes(installationId), null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await (await _server.AdminAsync(other)).PostAsync(Api.Routes.JoinCodes(installationId), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await (await _server.AdminAsync(main)).PostAsync(Api.Routes.JoinCodes(otherId), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ---------- 0.3.4: shu kompyuterdan qayta ulanish dublikat kalit yaratmaydi ----------

    private const string MachineA = "0123456789abcdef0123456789abcdef";
    private const string MachineB = "fedcba9876543210fedcba9876543210";

    private async Task<string> JoinKeyAsync(HttpClient main, Guid installationId, string name, string? machineId, ClientKind kind = ClientKind.Desktop)
    {
        var admin = await _server.AdminAsync(main, installationId);
        var code = await Read<JoinCodeResponse>(await admin.PostAsJsonAsync(Api.Routes.JoinCodes(installationId), new CreateJoinCodeRequest(kind), Api.Json));
        return (await Read<JoinInstallationResponse>(await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(installationId, code.Code, name, kind, machineId), Api.Json))).ApiKey;
    }

    private async Task<HttpStatusCode> StatusAsync(string apiKey) => (await Desktop(apiKey).GetAsync(Api.Routes.Employees)).StatusCode;

    private async Task<List<ApiKey>> KeysAsync(Guid installationId)
    {
        using var scope = _server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ServerDb>().ApiKeys.AsNoTracking().Where(k => k.InstallationId == installationId).ToListAsync();
    }

    /// <summary>
    /// E2: bir kompyuter identifikatori bilan qayta JOIN — shu o'rnatmadagi shu turdagi eski kalit bekor (401, sessiyalari yopiladi,
    /// audit «ApiKey Replaced»), yangisiga identifikator yoziladi. Boshqa tur (desktop ↔ agent), boshqa kompyuter va boshqa o'rnatma tegilmaydi.
    /// </summary>
    [Fact]
    public async Task Rejoin_from_the_same_computer_revokes_its_old_key_of_that_kind_in_that_installation_only()
    {
        var (main, a) = await _server.RegisterAsync("Asosiy");
        var (otherMain, b) = await _server.RegisterAsync("Boshqa korxona");

        var desktop1 = await JoinKeyAsync(main, a, "Kassa-PC", MachineA);
        var oldSession = await _server.AdminHttpAsync(desktop1, a);
        oldSession.DefaultRequestHeaders.Add(Api.ApiKeyHeader, desktop1);
        (await oldSession.GetAsync(Contracts.V2.ApiV2.Routes.Periods)).StatusCode.Should().Be(HttpStatusCode.OK);
        var agent1 = await JoinKeyAsync(main, a, "Kassa-PC (agent)", MachineA, ClientKind.Agent);
        var ombor = await JoinKeyAsync(main, a, "Ombor-PC", MachineB);
        var foreign = await JoinKeyAsync(otherMain, b, "Kassa-PC", MachineA);

        var desktop2 = await JoinKeyAsync(main, a, "Kassa-PC yangi nom", MachineA);
        (await StatusAsync(desktop1)).Should().Be(HttpStatusCode.Unauthorized, "shu kompyuterning eski desktop kaliti bekor");
        (await oldSession.GetAsync(Contracts.V2.ApiV2.Routes.Periods)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "eski kalit sessiyasi");
        (await StatusAsync(desktop2)).Should().Be(HttpStatusCode.OK);
        (await StatusAsync(agent1)).Should().Be(HttpStatusCode.OK, "desktop JOIN agent kalitiga tegmaydi");
        (await StatusAsync(ombor)).Should().Be(HttpStatusCode.OK, "boshqa kompyuter");
        (await StatusAsync(foreign)).Should().Be(HttpStatusCode.OK, "boshqa o'rnatma");

        var agent2 = await JoinKeyAsync(main, a, "Kassa-PC (agent)", MachineA, ClientKind.Agent);
        (await StatusAsync(agent1)).Should().Be(HttpStatusCode.Unauthorized, "agent ham almashadi");
        (await StatusAsync(agent2)).Should().Be(HttpStatusCode.OK);
        (await StatusAsync(desktop2)).Should().Be(HttpStatusCode.OK, "agent JOIN desktop kalitiga tegmaydi");

        await JoinKeyAsync(otherMain, b, "Kassa-PC", MachineA);
        (await StatusAsync(foreign)).Should().Be(HttpStatusCode.Unauthorized);
        ((await StatusAsync(desktop2)), (await StatusAsync(agent2))).Should().Be((HttpStatusCode.OK, HttpStatusCode.OK), "B'dagi qayta ulanish A'ga tegmaydi");

        var keys = await KeysAsync(a);
        keys.Where(k => k.RevokedAt == null).Select(k => (k.Name, k.Kind, k.MachineId)).Should().BeEquivalentTo(new (string, ClientKind, string?)[]
        {
            ("Asosiy", ClientKind.Desktop, null), ("Kassa-PC yangi nom", ClientKind.Desktop, MachineA),
            ("Kassa-PC (agent)", ClientKind.Agent, MachineA), ("Ombor-PC", ClientKind.Desktop, MachineB),
        });
        var replacedIds = keys.Where(k => k.RevokedAt != null).Select(k => k.Id).ToList();
        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        var audit = await db.AuditLog.AsNoTracking().Where(x => x.InstallationId == a && x.Entity == "ApiKey").ToListAsync();
        audit.Should().HaveCount(2).And.OnlyContain(x => x.Field == "Replaced" && x.Comment == "shu kompyuterdan qayta ulanish");
        audit.Select(x => x.EntityId).Should().BeEquivalentTo(replacedIds);
        audit.Select(x => x.NewValue).Should().BeEquivalentTo(["Kassa-PC (Desktop)", "Kassa-PC (agent) (Agent)"]);
        (await db.Sessions.AsNoTracking().Where(x => x.ApiKeyId != null && replacedIds.Contains(x.ApiKeyId.Value)).ToListAsync())
            .Should().NotBeEmpty().And.OnlyContain(x => x.RevokedAt != null, "eski kalit sessiyalari yopilgan");
    }

    /// <summary>
    /// E2: eski (identifikatorsiz) kalit nom bo'yicha almashadi — bo'sh joysiz, katta-kichik harfga qaramay, shu tur. Identifikatorli kalit
    /// nom bo'yicha almashmaydi (boshqa kompyuter shu nomda bo'lishi mumkin). Yaroqsiz identifikator — saqlanmaydi (nom bo'yicha).
    /// </summary>
    [Fact]
    public async Task Old_keys_without_machine_id_are_replaced_by_name_and_bad_machine_ids_are_ignored()
    {
        var (main, a) = await _server.RegisterAsync("Asosiy");
        var old = await JoinKeyAsync(main, a, "Kassa-PC", null);
        var oldAgent = await JoinKeyAsync(main, a, "Kassa-PC", null, ClientKind.Agent);
        var otherName = await JoinKeyAsync(main, a, "Ombor-PC", null);

        var withId = await JoinKeyAsync(main, a, "  kassa-pc ", MachineA);
        (await StatusAsync(old)).Should().Be(HttpStatusCode.Unauthorized, "eski kalit nom bo'yicha almashdi");
        (await StatusAsync(oldAgent)).Should().Be(HttpStatusCode.OK, "boshqa tur");
        (await StatusAsync(otherName)).Should().Be(HttpStatusCode.OK, "boshqa nom");

        var sameNameOtherPc = await JoinKeyAsync(main, a, "Kassa-PC", MachineB);
        (await StatusAsync(withId)).Should().Be(HttpStatusCode.OK, "identifikatorli kalit nom bo'yicha almashmaydi");
        (await StatusAsync(sameNameOtherPc)).Should().Be(HttpStatusCode.OK);

        var oldClient = await JoinKeyAsync(main, a, "OMBOR-PC", null); // eski klient qayta ulandi
        (await StatusAsync(otherName)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(oldClient)).Should().Be(HttpStatusCode.OK);

        var bad = new[] { "ABCDEF0123456789", "xyz", new string('a', ApiKey.MachineIdMaxLength + 1), "" };
        for (var i = 0; i < bad.Length; i++)
            await JoinKeyAsync(main, a, $"Sinov-{i}", bad[i]);
        (await KeysAsync(a)).Where(k => k.Name.StartsWith("Sinov-", StringComparison.Ordinal)).Should().HaveCount(bad.Length)
            .And.OnlyContain(k => k.MachineId == null && k.RevokedAt == null);
        (await KeysAsync(a)).Single(k => k.Name == "  kassa-pc ".Trim()).MachineId.Should().Be(MachineA);
    }

    [Fact]
    public async Task Join_attempts_are_rate_limited()
    {
        var (_, installationId) = await _server.RegisterAsync();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 7; i++)
            statuses.Add((await JoinAsync(installationId, $"{i:000000}")).StatusCode);
        statuses.Should().Contain(HttpStatusCode.TooManyRequests);
    }
}
