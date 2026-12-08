using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (4b-C): <c>admin merge-installation</c> — A (xato ro'yxat) → B (haqiqiy). Xodimlar tabel bo'yicha; dry-run hisobotda ism yo'q;
/// haqiqiy — <c>--expect &lt;iz&gt;</c> va texnik rejimda, bitta tranzaksiyada. Telefon tokeni bilan B da ishlaydi (alias), agent B ga
/// qayta ulanganda tanishlar takrorlanmaydi.
/// </summary>
public abstract class MergeInstallationScenarios : IAsyncLifetime
{
    protected TestServer Server = null!;

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public Task InitializeAsync()
    {
        if (CreateServer() is { } server)
            Server = server;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (Server is null)
            return;
        Server.Dispose();
        await CleanupAsync();
    }

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    // Sintetik ismlar — chiqishda bo'lmasligi tekshiriladi
    private static readonly string[] Names = ["Sinov Birinchi", "Sinov Ikkinchi", "Sinov Uchinchi", "Sinov To'rtinchi"];

    private sealed record World(
        Guid A, Guid B, HttpClient ADesktop, HttpClient BDesktop, string AKey, HttpClient Phone, HttpClient AAgent, Guid TerminalDevice,
        Dictionary<string, Guid> AIds, Dictionary<string, Guid> BIds, AttendanceEventDto Queued, DateTimeOffset PhoneCursor);

    private static HttpClient KeyClient(TestServer server, string key)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, key);
        return client;
    }

    private async Task<string> JoinAgentAsync(HttpClient desktop, Guid installation, string name)
    {
        var admin = await Server.AdminAsync(desktop, installation);
        var res = await admin.PostAsJsonAsync(Api.Routes.JoinCodes(installation), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json);
        res.EnsureSuccessStatusCode();
        var code = (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = await Server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(installation, code, name, ClientKind.Agent), Api.Json);
        join.EnsureSuccessStatusCode();
        return (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
    }

    /// <summary>
    /// B: tabel 1, 2, 3 (+ B ga xos 4). A: o'sha xodimlar (tabel 3 — «0003»), telefon, agent (terminal SN-1), yuz. A voqealari: tanish (SN-1),
    /// telefon (12-kun), sanadan oldingi (1-kun), B da takrori bor (tabel 2).
    /// </summary>
    private async Task<World> SeedAsync(string? bNameForTabel2 = null, bool aExtraActiveTabel9 = false)
    {
        var (bDesktop, b, _, _) = await Server.RegisterV2Async("Haqiqiy korxona");
        var (aDesktop, a, aKey, _) = await Server.RegisterV2Async("Ikkinchi korxona");
        var now = Server.Clock.GetUtcNow();

        var bEmployees = new[]
        {
            TestServer.Employee(Names[0]) with { TabelNo = "1" },
            TestServer.Employee(bNameForTabel2 ?? Names[1]) with { TabelNo = "2" },
            TestServer.Employee(Names[2]) with { TabelNo = "3" },
            TestServer.Employee(Names[3]) with { TabelNo = "4" },
        };
        await TestServer.PutEmployeesAsync(bDesktop, bEmployees);
        var aEmployees = new List<EmployeeDto>
        {
            TestServer.Employee(Names[0]) with { TabelNo = "1" },
            TestServer.Employee("  " + Names[1].ToUpperInvariant() + " ") with { TabelNo = "2" }, // bo'shliq/harf farqi — mos
            TestServer.Employee(Names[2]) with { TabelNo = "0003" },
            TestServer.Employee("Sinov Ketgan", active: false) with { TabelNo = "8" }, // nofaol, voqeasiz, B da yo'q — to'xtatmaydi
        };
        if (aExtraActiveTabel9)
            aEmployees.Add(TestServer.Employee("Sinov Yangi") with { TabelNo = "9" });
        await TestServer.PutEmployeesAsync(aDesktop, [.. aEmployees]);
        var aIds = aEmployees.ToDictionary(e => InstallationMerge.TabelKey(e.TabelNo!), e => e.Id);
        var bIds = bEmployees.ToDictionary(e => e.TabelNo!, e => e.Id);

        // A telefon: o'z xodimlari (A Id) bilan voqealar
        var (phone, _) = await Server.PairAsync(aDesktop, a);
        var phoneCursor = now + TimeSpan.FromMinutes(30); // telefon kursori B nusxalaridan yangiroq
        var events = new[]
        {
            new AttendanceEventDto(Guid.NewGuid(), aIds["1"], AttendanceType.In, At(12, 8, 1), null),
            new AttendanceEventDto(Guid.NewGuid(), aIds["2"], AttendanceType.In, At(12, 8, 2), null), // B da takrori bor
            new AttendanceEventDto(Guid.NewGuid(), aIds["1"], AttendanceType.In, At(1, 8, 0), null), // --events-since dan oldin
        };
        (await phone.PostAsJsonAsync(Api.Routes.Events, events, Api.Json)).EnsureSuccessStatusCode();
        (await bDesktop.PostAsJsonAsync(Api.Routes.Events, new[] { new AttendanceEventDto(Guid.NewGuid(), bIds["2"], AttendanceType.In, At(12, 8, 2), null) }, Api.Json))
            .EnsureSuccessStatusCode();

        // A agent: terminal SN-1, holat (DeviceId), tanish (tabel «3» → A da «0003»)
        var agent = KeyClient(Server, await JoinAgentAsync(aDesktop, a, "Agent-A"));
        var terminalDevice = Guid.NewGuid();
        (await agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new[] { new TerminalConfigDto("SN-1", "Kirish", TerminalMode.In, true) }, Api.Json)).EnsureSuccessStatusCode();
        (await agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus, new[] { new TerminalStatusV2Dto("SN-1", true, At(12, 8), null, 3, 1, 0, terminalDevice) }, Api.Json))
            .EnsureSuccessStatusCode();
        var taps = await agent.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, new[] { new TapDto("SN-1", 1, At(12, 7, 55), "3") }, Api.Json);
        taps.EnsureSuccessStatusCode();
        (await taps.Content.ReadFromJsonAsync<PostTapsResponse>(Api.Json))!.Accepted.Should().Equal(1);

        // A yuzi (tabel 1)
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            db.EmployeeFaces.Add(new EmployeeFace { InstallationId = a, EmployeeId = aIds["1"], Jpeg = [0xFF, 0xD8, 0xFF, 0xD9], UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        // Texnik rejim paytida navbatda qoladigan telefon voqeasi (A xodim Id'si bilan)
        var queued = new AttendanceEventDto(Guid.NewGuid(), aIds["3"], AttendanceType.Out, At(12, 18), null);
        return new World(a, b, aDesktop, bDesktop, aKey, phone, agent, terminalDevice, aIds, bIds, queued, phoneCursor);
    }

    private async Task<(int Code, string Output)> CliAsync(params string[] args)
    {
        using var scope = Server.Services.CreateScope();
        var output = new StringWriter();
        var code = await AdminCli.RunAsync(["admin", .. args], scope.ServiceProvider.GetRequiredService<ServerDb>(), Server.Clock, output);
        return (code, output.ToString());
    }

    private Task<(int Code, string Output)> MergeAsync(World w, params string[] extra) =>
        CliAsync(["merge-installation", "--from", w.A.ToString(), "--to", w.B.ToString(), "--events-since", "2026-10-05", .. extra]);

    private static string FingerprintOf(string output) => Regex.Match(output, "Iz: (\\S+)").Groups[1].Value;

    private async Task<T> DbAsync<T>(Func<ServerDb, Task<T>> query)
    {
        using var scope = Server.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ServerDb>());
    }

    private static void ShouldHaveNoNames(string output)
    {
        foreach (var name in Names.Append("Sinov Ketgan").Append("Sinov Yangi"))
            output.Should().NotContainEquivalentOf(name, "chiqishda xodim ismi yo'q (PII) — faqat tabel va sonlar");
        output.Should().NotContain("Sinov");
    }

    protected async Task Dry_run_reports_by_tabel_without_names_and_changes_nothing()
    {
        var w = await SeedAsync();
        var aEvents = await DbAsync(db => db.Events.CountAsync(e => e.InstallationId == w.A));

        var (code, output) = await MergeAsync(w, "--dry-run");

        code.Should().Be(AdminCli.Ok, output);
        ShouldHaveNoNames(output);
        output.Should().Contain("tabel 1: ism mos: ha · voqea 1 (2026-10-12: 1) · yuz ko'chadi")
            .And.Contain("tabel 2: ism mos: ha · voqea 0 · takror 1")
            .And.Contain("tabel 3: ism mos: ha · voqea 1 (2026-10-12: 1)")
            .And.Contain("tabel 8: ism mos: — · voqea 0 — B da yo'q (ko'chadigan narsasi yo'q, o'tkaziladi)")
            .And.Contain("Voqealar: ko'chadi 2, B da takror (A da qoladi) 1, sanadan oldin (A da qoladi) 1")
            .And.Contain("Yaqin takror (≤2 daq): 0" + Environment.NewLine)
            .And.Contain("Yaqin, turi boshqa (≤2 daq): 0" + Environment.NewLine)
            .And.Contain("B da bekor qilingan, A da tirik (aniq vaqt): 0" + Environment.NewLine)
            .And.Contain("Yuzlar: ko'chadi 1")
            .And.Contain("Telefonlar: 1 (token o'sha — qayta juftlash shart emas), alias: 3")
            .And.Contain("Terminal tanishlari (dedup): ko'chadi 1")
            .And.Contain("A kalitlari bekor qilinadi: desktop 1, agent 1")
            .And.Contain("Tayyor.");
        FingerprintOf(output).Should().MatchRegex("^4-\\d+-1$", "A voqealari 4 (3 telefon + 1 tanish), max Seq, B voqealari 1");
        (await DbAsync(db => db.Events.CountAsync(e => e.InstallationId == w.A))).Should().Be(aEvents, "dry-run hech narsa o'zgartirmaydi");
        (await DbAsync(db => db.EmployeeAliases.CountAsync())).Should().Be(0);
        (await KeyClient(Server, w.AKey).GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK, "A kaliti hali faol");
    }

    protected async Task Real_merge_moves_everything_phone_keeps_working_and_agent_rejoins_without_duplicates()
    {
        var w = await SeedAsync();
        const string hardwareId = "0123456789abcdef0123456789abcdef"; // 0.3.5: telefonning apparat identifikatori (qayta bog'lash uchun)
        (await DbAsync(db => db.Devices.Where(d => d.InstallationId == w.A && d.Name == "Qorovul-1")
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.HardwareId, hardwareId)))).Should().Be(1);
        var bMaxSeqBefore = await DbAsync(db => db.Events.MaxAsync(e => e.Seq));
        var fingerprint = FingerprintOf((await MergeAsync(w, "--dry-run")).Output);
        (await CliAsync("maintenance", "on")).Code.Should().Be(AdminCli.Ok);
        await ShouldBe503Async(w.Phone.PostAsJsonAsync(Api.Routes.Events, new[] { w.Queued }, Api.Json)); // telefon navbatda saqlaydi
        Server.Clock.Advance(TimeSpan.FromHours(1));

        var (code, output) = await MergeAsync(w, "--expect", fingerprint);

        code.Should().Be(AdminCli.Ok, output);
        ShouldHaveNoNames(output);
        output.Should().Contain("Bajarildi: voqea 2, takror 1, yuz 1, telefon 1, terminal 1, tanish 1, alias 3, kalit 2");

        // Voqealar: B xodimlariga, yangi Seq bilan, DeviceId saqlangan (qo'lda emas)
        var bEvents = await DbAsync(db => db.Events.AsNoTracking().Where(e => e.InstallationId == w.B).ToListAsync());
        bEvents.Should().HaveCount(3);
        var tap = bEvents.Single(e => e.EmployeeId == w.BIds["3"]);
        tap.DeviceId.Should().Be(w.TerminalDevice);
        tap.Seq.Should().BeGreaterThan(bMaxSeqBefore);
        var phoneDevice = await DbAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.InstallationId == w.B && d.Name == "Qorovul-1"));
        phoneDevice.HardwareId.Should().Be(hardwareId, "0.3.5: ko'chgan telefon keyingi qayta bog'lashda ham taniladi");
        bEvents.Single(e => e.EmployeeId == w.BIds["1"]).DeviceId.Should().Be(phoneDevice.Id);
        var aLeft = await DbAsync(db => db.Events.AsNoTracking().Where(e => e.InstallationId == w.A).ToListAsync());
        aLeft.Should().HaveCount(2, "takror va sanadan oldingi A da qoladi");

        // Qurilmalar, terminal, tanishlar, yuz, alias
        (await DbAsync(db => db.Devices.AnyAsync(d => d.InstallationId == w.A && d.Id == phoneDevice.Id))).Should().BeFalse("telefon B ga ko'chdi");
        (await DbAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.InstallationId == w.B && d.Id == w.TerminalDevice)))
            .TokenHash.Should().Be(TerminalDevices.TokenHashOf(w.B, w.TerminalDevice));
        (await DbAsync(db => db.Terminals.AnyAsync(t => t.InstallationId == w.B && t.Serial == "SN-1" && t.DeviceId == w.TerminalDevice))).Should().BeTrue();
        (await DbAsync(db => db.TerminalTaps.CountAsync(t => t.InstallationId == w.B))).Should().Be(1);
        (await DbAsync(db => db.EmployeeFaces.AnyAsync(f => f.InstallationId == w.B && f.EmployeeId == w.BIds["1"]))).Should().BeTrue();
        (await DbAsync(db => db.EmployeeAliases.AsNoTracking().Where(x => x.InstallationId == w.B).ToListAsync()))
            .Select(x => (x.AliasId, x.EmployeeId)).Should().BeEquivalentTo([(w.AIds["1"], w.BIds["1"]), (w.AIds["2"], w.BIds["2"]), (w.AIds["3"], w.BIds["3"])]);

        // A kalitlari bekor, audit ikkalasida
        (await KeyClient(Server, w.AKey).GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await w.AAgent.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, new[] { new TapDto("SN-1", 2, At(12, 9), "1") }, Api.Json))
            .StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await DbAsync(db => db.AuditLog.CountAsync(x => (x.InstallationId == w.A && x.Field == "MergedInto") || (x.InstallationId == w.B && x.Field == "MergedFrom"))))
            .Should().Be(2);

        // Texnik rejim tugadi — telefon tokeni o'sha: navbatdagi A-Id voqeasi B xodimiga tushadi, 401 yo'q
        (await CliAsync("maintenance", "off")).Code.Should().Be(AdminCli.Ok);
        var res = await w.Phone.PostAsJsonAsync(Api.Routes.Events, new[] { w.Queued }, Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, "alias — 400 «noma'lum xodim» emas");
        (await res.Content.ReadFromJsonAsync<PostEventsResponse>(Api.Json))!.Accepted.Should().Equal(w.Queued.Id);
        var arrived = await DbAsync(db => db.Events.AsNoTracking().SingleAsync(e => e.Id == w.Queued.Id));
        (arrived.InstallationId, arrived.EmployeeId, arrived.DeviceId).Should().Be((w.B, w.BIds["3"], phoneDevice.Id));

        // Telefon xodimlar ro'yxati (eski kursor bilan): B xodimlari faol, A Id'lari nofaol
        var since = Uri.EscapeDataString(w.PhoneCursor.ToString("O"));
        var list = (await w.Phone.GetFromJsonAsync<List<EmployeeDto>>($"{Api.Routes.Employees}?updatedSince={since}", Api.Json))!;
        list.Where(e => e.IsActive).Select(e => e.Id).Should().BeEquivalentTo(w.BIds.Values, "B nusxalari qayta berildi");
        list.Where(e => !e.IsActive).Select(e => e.Id).Should().BeEquivalentTo([w.AIds["1"], w.AIds["2"], w.AIds["3"]]);
        (await w.Phone.GetAsync(Api.Routes.Events + "?sinceSeq=0")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Agent B ga qayta ulanadi (kursor saqlangan): eski tanish — takror, yangisi — o'sha qurilmaga
        var agent = KeyClient(Server, await JoinAgentAsync(w.BDesktop, w.B, "Agent-B"));
        (await agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new[] { new TerminalConfigDto("SN-1", "Kirish", TerminalMode.In, true) }, Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK, "A agenti bekor — terminal egasi emas");
        (await agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus, new[] { new TerminalStatusV2Dto("SN-1", true, At(12, 9), null, 3, 1, 0, w.TerminalDevice) }, Api.Json))
            .EnsureSuccessStatusCode();
        var again = await agent.PostAsJsonAsync(ApiV2.Routes.TerminalTaps,
            new[] { new TapDto("SN-1", 1, At(12, 7, 55), "3"), new TapDto("SN-1", 2, At(12, 9, 30), "1") }, Api.Json);
        again.EnsureSuccessStatusCode();
        var tapResult = (await again.Content.ReadFromJsonAsync<PostTapsResponse>(Api.Json))!;
        tapResult.Duplicate.Should().Equal(1);
        tapResult.Accepted.Should().Equal(2);
        (await DbAsync(db => db.Events.CountAsync(e => e.InstallationId == w.B && e.EmployeeId == w.BIds["3"] && e.DeviceId == w.TerminalDevice)))
            .Should().Be(1, "eski tanish qayta yozilmadi");
        (await DbAsync(db => db.Devices.CountAsync(d => d.InstallationId == w.B && d.Id == w.TerminalDevice))).Should().Be(1);
    }

    protected async Task Name_mismatch_and_missing_tabel_stop_the_merge_unless_allowed()
    {
        var w = await SeedAsync(bNameForTabel2: "Sinov Boshqa", aExtraActiveTabel9: true);
        await CliAsync("maintenance", "on");

        var (code, output) = await MergeAsync(w, "--dry-run");
        code.Should().Be(AdminCli.Failed);
        ShouldHaveNoNames(output);
        output.Should().Contain("tabel 2: ism mos: YO'Q").And.Contain("TO'XTASH: ism mos emas")
            .And.Contain("tabel 9: ism mos: — · voqea 0 — TO'XTASH: B da yo'q")
            .And.Contain("TO'XTATILDI");
        var fingerprint = FingerprintOf(output);

        (code, output) = await MergeAsync(w, "--expect", fingerprint);
        code.Should().Be(AdminCli.Failed, "haqiqiy ham to'xtaydi");
        (await DbAsync(db => db.EmployeeAliases.CountAsync())).Should().Be(0);
        (await DbAsync(db => db.Events.CountAsync(e => e.InstallationId == w.A))).Should().Be(4, "hech narsa ko'chmadi");
        (await KeyClient(Server, w.AKey).GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK, "A kalitlari tegilmadi");

        // Ism farqi — faqat sanalgan tabel uchun ruxsat; yo'q tabel baribir to'xtatadi
        (code, output) = await MergeAsync(w, "--dry-run", "--allow-name-mismatch", "2");
        code.Should().Be(AdminCli.Failed);
        output.Should().Contain("tabel 2: ism mos: YO'Q (ruxsat berilgan)").And.NotContain("tabel 2: ism mos: YO'Q (ruxsat berilgan) · voqea 0 · takror 1 —");
        output.Should().Contain("tabel 9");
    }

    protected async Task Real_merge_needs_expect_matching_fingerprint_and_maintenance()
    {
        var w = await SeedAsync();
        var fingerprint = FingerprintOf((await MergeAsync(w, "--dry-run")).Output);

        (await MergeAsync(w)).Code.Should().Be(AdminCli.Usage, "--expect siz haqiqiy ishlamaydi");
        var (code, output) = await MergeAsync(w, "--expect", fingerprint);
        code.Should().Be(AdminCli.Failed);
        output.Should().Contain("Texnik xizmat rejimi o'chiq");

        // Orada yangi voqea (telefon) — iz o'zgaradi, to'xtaydi
        (await w.Phone.PostAsJsonAsync(Api.Routes.Events, new[] { new AttendanceEventDto(Guid.NewGuid(), w.AIds["1"], AttendanceType.Out, At(12, 12), null) }, Api.Json))
            .EnsureSuccessStatusCode();
        await CliAsync("maintenance", "on");
        (code, output) = await MergeAsync(w, "--expect", fingerprint);
        code.Should().Be(AdminCli.Failed);
        output.Should().Contain("iz mos emas");
        (await DbAsync(db => db.EmployeeAliases.CountAsync())).Should().Be(0, "hech narsa yozilmadi");

        (code, output) = await CliAsync("merge-installation", "--from", w.A.ToString(), "--to", w.A.ToString(), "--dry-run");
        code.Should().Be(AdminCli.Usage);
    }

    /// <summary>B va A: tabel 1–3, ismlar bir xil; <paramref name="sameIds"/> — A xodimlari B Id'lari bilan (bir manbadan ro'yxatdan o'tgan).</summary>
    private async Task<(Guid A, Guid B, HttpClient ADesktop, HttpClient BDesktop, Dictionary<string, Guid> AIds, Dictionary<string, Guid> BIds)> TwoAsync(bool sameIds = false)
    {
        var (bDesktop, b, _, _) = await Server.RegisterV2Async("Haqiqiy korxona");
        var (aDesktop, a, _, _) = await Server.RegisterV2Async("Ikkinchi korxona");
        var bEmployees = Enumerable.Range(1, 3).Select(i => TestServer.Employee(Names[i - 1]) with { TabelNo = $"{i}" }).ToArray();
        var aEmployees = bEmployees.Select(e => sameIds ? e : TestServer.Employee(e.FullName) with { TabelNo = e.TabelNo }).ToArray();
        await TestServer.PutEmployeesAsync(bDesktop, bEmployees);
        await TestServer.PutEmployeesAsync(aDesktop, aEmployees);
        return (a, b, aDesktop, bDesktop, aEmployees.ToDictionary(e => e.TabelNo!, e => e.Id), bEmployees.ToDictionary(e => e.TabelNo!, e => e.Id));
    }

    private static async Task PostEventsAsync(HttpClient client, params AttendanceEventDto[] events) =>
        (await client.PostAsJsonAsync(Api.Routes.Events, events, Api.Json)).EnsureSuccessStatusCode();

    private Task<(int Code, string Output)> MergeAsync(Guid a, Guid b, params string[] extra) =>
        CliAsync(["merge-installation", "--from", a.ToString(), "--to", b.ToString(), .. extra]);

    /// <summary>dry-run → texnik rejim → haqiqiy (--expect) → texnik rejim o'chadi.</summary>
    private async Task<string> MergeForRealAsync(Guid a, Guid b)
    {
        var (code, dry) = await MergeAsync(a, b, "--dry-run");
        code.Should().Be(AdminCli.Ok, dry);
        (await CliAsync("maintenance", "on")).Code.Should().Be(AdminCli.Ok);
        Server.Clock.Advance(TimeSpan.FromMinutes(10));
        (code, var output) = await MergeAsync(a, b, "--expect", FingerprintOf(dry));
        code.Should().Be(AdminCli.Ok, output);
        (await CliAsync("maintenance", "off")).Code.Should().Be(AdminCli.Ok);
        return output;
    }

    /// <summary>
    /// M1: A va B da xodim Id'si bir xil (X) — X → X taxallus yaratilmaydi: telefon xodimlar ro'yxatida X bitta va faol (aks holda
    /// «taxallus» nofaol nusxasi telefonda xodimni nofaol qilardi).
    /// </summary>
    protected async Task Same_employee_id_in_both_installations_gets_no_self_alias()
    {
        var (a, b, aDesktop, _, aIds, bIds) = await TwoAsync(sameIds: true);
        aIds.Should().BeEquivalentTo(bIds);
        var (phone, _) = await Server.PairAsync(aDesktop, a);
        await PostEventsAsync(phone, new AttendanceEventDto(Guid.NewGuid(), aIds["1"], AttendanceType.In, At(12, 8), null));

        (await MergeAsync(a, b, "--dry-run")).Output.Should().Contain("alias: 0");
        var output = await MergeForRealAsync(a, b);

        output.Should().Contain("alias 0");
        (await DbAsync(db => db.EmployeeAliases.CountAsync())).Should().Be(0);
        (await DbAsync(db => db.Events.AsNoTracking().SingleAsync(e => e.InstallationId == b))).EmployeeId.Should().Be(bIds["1"]);
        var list = (await phone.GetFromJsonAsync<List<EmployeeDto>>(Api.Routes.Employees, Api.Json))!;
        list.Select(e => e.Id).Should().OnlyHaveUniqueItems("xodim telefonga bir marta");
        list.Where(e => bIds.Values.Contains(e.Id)).Should().HaveCount(3).And.OnlyContain(e => e.IsActive);
    }

    /// <summary>
    /// M2 qaytarildi: aniq o'sha (xodim, tur, tick) — o'sha tanish (eski desktop terminalni o'qigan, A agenti ham yozgan); B da buxgalter uni
    /// xato tanish deb bekor qilgan — qarori ustun: A ning tirik nusxasi takror sifatida A da qoladi (ko'chsa xato tanish qaytib hisobga
    /// kirardi). Hisobotda alohida ma'lumot qatori, tabel bo'yicha (ismsiz), to'xtatmaydi.
    /// </summary>
    protected async Task Voided_b_event_at_the_same_tick_wins_and_the_live_a_copy_stays_in_a()
    {
        var (a, b, aDesktop, bDesktop, aIds, bIds) = await TwoAsync();
        var voided = new AttendanceEventDto(Guid.NewGuid(), bIds["1"], AttendanceType.In, At(12, 8), null);
        await PostEventsAsync(bDesktop, voided);
        await DbAsync(db => db.Events.Where(e => e.Id == voided.Id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.IsVoided, true).SetProperty(e => e.VoidedAt, Server.Clock.GetUtcNow()).SetProperty(e => e.VoidReason, "xato")));
        var live = new AttendanceEventDto(Guid.NewGuid(), aIds["1"], AttendanceType.In, At(12, 8), null);
        await PostEventsAsync(aDesktop, live);

        var (code, dry) = await MergeAsync(a, b, "--dry-run");
        code.Should().Be(AdminCli.Ok, "ma'lumot qatori — to'xtatmaydi");
        ShouldHaveNoNames(dry);
        dry.Should().Contain("tabel 1: ism mos: ha · voqea 0 · takror 1")
            .And.Contain("Voqealar: ko'chadi 0, B da takror (A da qoladi) 1")
            .And.Contain("B da bekor qilingan, A da tirik (aniq vaqt): 1 — tabel 1 (1)" + Environment.NewLine)
            .And.Contain("Yaqin takror (≤2 daq): 0" + Environment.NewLine);

        (await MergeForRealAsync(a, b)).Should().Contain("B da bekor qilingan, A da tirik (aniq vaqt): 1 — tabel 1 (1)", "haqiqiy hisobotda ham");
        var aEvents = await DbAsync(db => db.Events.AsNoTracking().Where(e => e.InstallationId == a).ToListAsync());
        aEvents.Select(e => (e.Id, e.IsVoided)).Should().Equal([(live.Id, false)], "A nusxasi takror — A da qoladi");
        var bEvents = await DbAsync(db => db.Events.AsNoTracking().Where(e => e.InstallationId == b).ToListAsync());
        bEvents.Select(e => (e.Id, e.EmployeeId, e.IsVoided)).Should().Equal([(voided.Id, bIds["1"], true)], "B da faqat bekor qilingani — xato tanish qaytmadi");
    }

    /// <summary>M3: bekor qilingan A voqeasi ko'chsa ham hisobga kirmaydi — B ning tirik voqeasiga yaqin bo'lsa ham «yaqin takror» emas (aks holda yolg'on «to'xtash»).</summary>
    protected async Task Voided_a_event_near_a_live_b_event_is_not_a_near_duplicate()
    {
        var (a, b, aDesktop, bDesktop, aIds, bIds) = await TwoAsync();
        await PostEventsAsync(bDesktop,
            new AttendanceEventDto(Guid.NewGuid(), bIds["1"], AttendanceType.In, At(12, 8), null),
            new AttendanceEventDto(Guid.NewGuid(), bIds["2"], AttendanceType.Out, At(12, 18), null));
        var voidedSame = new AttendanceEventDto(Guid.NewGuid(), aIds["1"], AttendanceType.In, At(12, 8, 1), null);   // shu tur, 1 daqiqa
        var voidedOther = new AttendanceEventDto(Guid.NewGuid(), aIds["2"], AttendanceType.In, At(12, 18, 1), null); // boshqa tur, 1 daqiqa
        await PostEventsAsync(aDesktop, voidedSame, voidedOther);
        await DbAsync(db => db.Events.Where(e => e.Id == voidedSame.Id || e.Id == voidedOther.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsVoided, true)));

        var (code, dry) = await MergeAsync(a, b, "--dry-run");

        code.Should().Be(AdminCli.Ok, dry);
        dry.Should().Contain("Voqealar: ko'chadi 2, B da takror (A da qoladi) 0")
            .And.Contain("Yaqin takror (≤2 daq): 0" + Environment.NewLine)
            .And.Contain("Yaqin, turi boshqa (≤2 daq): 0" + Environment.NewLine);
    }

    /// <summary>
    /// H1(a): ko'chadigan A voqeasi B xodimining shu turdagi TIRIK voqeasiga ≤ 2 daqiqa yaqin (aniq vaqt emas) — «yaqin takror», tabel
    /// bo'yicha soni (ismsiz); M4: boshqa turdagi tirik voqeaga yaqin (almashinuvchi terminal: bir tanish A da Out, B da In) — alohida
    /// «yaqin, turi boshqa» qatori. Ikkalasi to'xtatmaydi, iz o'zgarmaydi; B ning bekor qilinganlari sanalmaydi.
    /// </summary>
    protected async Task Near_duplicates_within_two_minutes_are_reported_by_tabel_without_stopping()
    {
        var (a, b, aDesktop, bDesktop, aIds, bIds) = await TwoAsync();
        var voidedNear = new AttendanceEventDto(Guid.NewGuid(), bIds["2"], AttendanceType.In, At(12, 8, 4), null);
        var voidedNearOther = new AttendanceEventDto(Guid.NewGuid(), bIds["2"], AttendanceType.Out, At(12, 8, 4), null);
        await PostEventsAsync(bDesktop,
            new AttendanceEventDto(Guid.NewGuid(), bIds["1"], AttendanceType.In, At(12, 8), null),
            new AttendanceEventDto(Guid.NewGuid(), bIds["2"], AttendanceType.In, At(12, 8), null),
            voidedNear,
            voidedNearOther,
            new AttendanceEventDto(Guid.NewGuid(), bIds["3"], AttendanceType.In, At(12, 8), null));
        await DbAsync(db => db.Events.Where(e => e.Id == voidedNear.Id || e.Id == voidedNearOther.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsVoided, true)));
        await PostEventsAsync(aDesktop,
            new AttendanceEventDto(Guid.NewGuid(), aIds["1"], AttendanceType.In, At(12, 8, 1), null),   // 1 daqiqa — yaqin takror
            new AttendanceEventDto(Guid.NewGuid(), aIds["1"], AttendanceType.Out, At(12, 18), null),    // uzoq
            new AttendanceEventDto(Guid.NewGuid(), aIds["2"], AttendanceType.In, At(12, 8, 3), null),   // 3 daqiqa; 08:04 dagi In va Out bekor qilingan
            new AttendanceEventDto(Guid.NewGuid(), aIds["3"], AttendanceType.Out, At(12, 8, 1), null)); // boshqa tur — M4

        var (code, dry) = await MergeAsync(a, b, "--dry-run");

        code.Should().Be(AdminCli.Ok, "yaqin takror to'xtatmaydi — operator tahlil qiladi");
        ShouldHaveNoNames(dry);
        dry.Should().Contain("Voqealar: ko'chadi 4, B da takror (A da qoladi) 0").And.Contain("Yaqin takror (≤2 daq): 1 — tabel 1 (1)" + Environment.NewLine)
            .And.Contain("Yaqin, turi boshqa (≤2 daq): 1 — tabel 3 (1)" + Environment.NewLine)
            .And.Contain("B da bekor qilingan, A da tirik (aniq vaqt): 0" + Environment.NewLine)
            .And.Contain("Tayyor.");
        FingerprintOf(dry).Should().MatchRegex("^4-\\d+-5$", "iz o'sha: A voqealari soni, max Seq, B voqealari soni");
        (await MergeForRealAsync(a, b)).Should().Contain("Yaqin takror (≤2 daq): 1 — tabel 1 (1)", "haqiqiy hisobotda ham")
            .And.Contain("Yaqin, turi boshqa (≤2 daq): 1 — tabel 3 (1)");
    }

    private static async Task ShouldBe503Async(Task<HttpResponseMessage> request) =>
        (await request).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
}

public sealed class MergeInstallationTests : MergeInstallationScenarios
{
    protected override TestServer CreateServer() => new()
    {
        Settings = new Dictionary<string, string> { [MaintenanceMode.CacheSecondsSetting] = "0" },
    };

    [Fact] public Task Dry_run_reports_by_tabel_without_names_and_changes_nothing_() => Dry_run_reports_by_tabel_without_names_and_changes_nothing();
    [Fact] public Task Real_merge_moves_everything_phone_keeps_working_and_agent_rejoins_without_duplicates_() => Real_merge_moves_everything_phone_keeps_working_and_agent_rejoins_without_duplicates();
    [Fact] public Task Name_mismatch_and_missing_tabel_stop_the_merge_unless_allowed_() => Name_mismatch_and_missing_tabel_stop_the_merge_unless_allowed();
    [Fact] public Task Real_merge_needs_expect_matching_fingerprint_and_maintenance_() => Real_merge_needs_expect_matching_fingerprint_and_maintenance();
    [Fact] public Task Same_employee_id_in_both_installations_gets_no_self_alias_() => Same_employee_id_in_both_installations_gets_no_self_alias();
    [Fact] public Task Voided_b_event_at_the_same_tick_wins_and_the_live_a_copy_stays_in_a_() => Voided_b_event_at_the_same_tick_wins_and_the_live_a_copy_stays_in_a();
    [Fact] public Task Voided_a_event_near_a_live_b_event_is_not_a_near_duplicate_() => Voided_a_event_near_a_live_b_event_is_not_a_near_duplicate();
    [Fact] public Task Near_duplicates_within_two_minutes_are_reported_by_tabel_without_stopping_() => Near_duplicates_within_two_minutes_are_reported_by_tabel_without_stopping();
}

/// <summary>Xuddi shu ssenariylar PostgreSQL'da (UPDATE … RETURNING, ExecuteUpdate, timestamptz) — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class MergeInstallationPostgresTests : MergeInstallationScenarios
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer() => string.IsNullOrWhiteSpace(Admin)
        ? null
        : new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString)
        {
            Settings = new Dictionary<string, string> { [MaintenanceMode.CacheSecondsSetting] = "0" },
        };

    protected override async Task CleanupAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact] public Task Dry_run_reports_by_tabel_without_names_and_changes_nothing_() => Dry_run_reports_by_tabel_without_names_and_changes_nothing();
    [PostgresFact] public Task Real_merge_moves_everything_phone_keeps_working_and_agent_rejoins_without_duplicates_() => Real_merge_moves_everything_phone_keeps_working_and_agent_rejoins_without_duplicates();
    [PostgresFact] public Task Name_mismatch_and_missing_tabel_stop_the_merge_unless_allowed_() => Name_mismatch_and_missing_tabel_stop_the_merge_unless_allowed();
    [PostgresFact] public Task Real_merge_needs_expect_matching_fingerprint_and_maintenance_() => Real_merge_needs_expect_matching_fingerprint_and_maintenance();
    [PostgresFact] public Task Same_employee_id_in_both_installations_gets_no_self_alias_() => Same_employee_id_in_both_installations_gets_no_self_alias();
    [PostgresFact] public Task Voided_b_event_at_the_same_tick_wins_and_the_live_a_copy_stays_in_a_() => Voided_b_event_at_the_same_tick_wins_and_the_live_a_copy_stays_in_a();
    [PostgresFact] public Task Voided_a_event_near_a_live_b_event_is_not_a_near_duplicate_() => Voided_a_event_near_a_live_b_event_is_not_a_near_duplicate();
    [PostgresFact] public Task Near_duplicates_within_two_minutes_are_reported_by_tabel_without_stopping_() => Near_duplicates_within_two_minutes_are_reported_by_tabel_without_stopping();
}
