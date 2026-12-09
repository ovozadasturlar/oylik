using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Data.Sync;
using Oylik.Server.V2;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B1.5 (docs/api-v2.md §6, docs/reja-agent-kopterminal.md §1–2): terminallar nusxasi (egasi — agent), holat (DeviceId agentdan),
/// xom tanish → server qarori (4 rejim), A10 manbalar orasida, idempotentlik (eski v1 voqea bilan ham), ruxsatlar.
/// </summary>
public sealed class TerminalsV2Tests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HttpClient _desktop = null!;
    private HttpClient _bux = null!;
    private HttpClient _agent = null!;
    private string _apiKey = "";
    private Guid _installation;
    private readonly Dictionary<string, Guid> _deviceIds = new()
    {
        ["SN-IN"] = Guid.NewGuid(), ["SN-OUT"] = Guid.NewGuid(), ["SN-BTN"] = Guid.NewGuid(), ["SN-AUTO"] = Guid.NewGuid(),
    };
    private EmployeeV2Dto _olim = null!, _sanjar = null!, _sardor = null!, _nodir = null!;

    private static DateTimeOffset At(int day, int hour, int minute = 0, int second = 0) => new(2026, 10, day, hour, minute, second, TimeSpan.FromHours(5));

    public async Task InitializeAsync()
    {
        var (desktop, id, apiKey, password) = await _server.RegisterV2Async();
        (_desktop, _installation, _apiKey) = (desktop, id, apiKey);
        (_bux, _) = await _server.LoginV2Async(apiKey, "admin", password);
        _agent = await JoinAgentAsync("Agent (1-zavod)");
        _olim = await CreateAsync("Олим ака");
        _sanjar = await CreateAsync("Санжар");
        _sardor = await CreateAsync("Сардор");
        _nodir = await CreateAsync("Нодир");

        (await _agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>
        {
            new("SN-IN", "Kirish", TerminalMode.In, true, "DS-K1T343MX"),
            new("SN-OUT", "Chiqish", TerminalMode.Out, true),
            new("SN-BTN", "Asosiy", TerminalMode.Button, true),
            new("SN-AUTO", "Garaj", TerminalMode.Auto, true),
        }, Api.Json)).EnsureSuccessStatusCode();
        (await _agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus,
            _deviceIds.Select(d => new TerminalStatusV2Dto(d.Key, true, At(12, 8), null, 4, 3, 0, d.Value)).ToList(), Api.Json)).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _server.Dispose();
        return Task.CompletedTask;
    }

    private HttpClient KeyClient(string apiKey)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        return http;
    }

    private async Task<HttpClient> JoinAgentAsync(string name)
    {
        var desktop = new ServerClient("http://localhost", _apiKey, await _server.AdminHttpAsync(_apiKey));
        var code = (await desktop.CreateJoinCodeAsync(_installation, ClientKind.Agent)).Code;
        var joined = await new ServerClient("http://localhost", null, _server.CreateClient()).JoinAsync(_installation, code, name, ClientKind.Agent);
        return KeyClient(joined.ApiKey);
    }

    private async Task<EmployeeV2Dto> CreateAsync(string name)
    {
        var res = await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name), Api.Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<EmployeeV2Dto>(Api.Json))!;
    }

    private static long _serialNo = 100;

    private static TapDto Tap(string serial, EmployeeV2Dto e, DateTimeOffset at, string? button = null) => new(serial, Interlocked.Increment(ref _serialNo), at, e.TabelNo!, button);

    private async Task<PostTapsResponse> PostTapsAsync(HttpClient agent, params TapDto[] taps)
    {
        var res = await agent.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, taps.ToList(), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<PostTapsResponse>(Api.Json))!;
    }

    /// <summary>Tanish qatori: natija va (o'tkazilgan bo'lsa) qaysi voqeaga bog'langani.</summary>
    private async Task<(TapResult Result, Guid? EventId)> TapRowAsync(string serial, long serialNo)
    {
        using var scope = _server.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<ServerDb>().TerminalTaps.AsNoTracking()
            .SingleAsync(t => t.InstallationId == _installation && t.TerminalSerial == serial && t.SerialNo == serialNo);
        return (row.Result, row.EventId);
    }

    private async Task<List<ServerEventDto>> EventsAsync(Guid employeeId)
    {
        var (phone, _) = await _server.PairAsync(_desktop, _installation);
        var page = (await phone.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0", Api.Json))!;
        return page.Events.Where(e => e.EmployeeId == employeeId && !e.IsVoided).OrderBy(e => e.OccurredAt).ToList();
    }

    private static async Task ProblemAsync(HttpResponseMessage res, HttpStatusCode status, string? code = null)
    {
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());
        if (code is not null)
            (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(code);
    }

    /// <summary>
    /// Reja §0.4: Devices kaliti (InstallationId, Id) — bir xil terminal (agent beradigan DeviceId) ikkinchi o'rnatmaga o'tsa
    /// (agent qayta ulandi) holat 204, tanishlar qabul qilinadi; har o'rnatmada o'z qatori va nomi, birinchisi buzilmaydi.
    /// </summary>
    [Fact]
    public async Task Same_terminal_device_id_works_in_a_second_installation()
    {
        var (desktop2, installation2, apiKey2, password2) = await _server.RegisterV2Async("2-korxona");
        var (bux2, _) = await _server.LoginV2Async(apiKey2, "admin", password2);
        var code = (await new ServerClient("http://localhost", apiKey2, await _server.AdminHttpAsync(apiKey2)).CreateJoinCodeAsync(installation2, ClientKind.Agent)).Code;
        var agent2 = KeyClient((await new ServerClient("http://localhost", null, _server.CreateClient())
            .JoinAsync(installation2, code, "Agent (2-zavod)", ClientKind.Agent)).ApiKey);
        var res = await bux2.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Бекзод"), Api.Json);
        var bekzod = (await res.Content.ReadFromJsonAsync<EmployeeV2Dto>(Api.Json))!;

        var deviceId = _deviceIds["SN-IN"];
        (await agent2.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto> { new("SN-IN", "Darvoza", TerminalMode.In, true) }, Api.Json))
            .EnsureSuccessStatusCode();
        var status = await agent2.PostAsJsonAsync(ApiV2.Routes.TerminalStatus,
            new List<TerminalStatusV2Dto> { new("SN-IN", true, At(12, 9), null, 1, 1, 0, deviceId) }, Api.Json);
        status.StatusCode.Should().Be(HttpStatusCode.NoContent, await status.Content.ReadAsStringAsync());

        var tap = Tap("SN-IN", bekzod, At(12, 9, 5));
        (await PostTapsAsync(agent2, tap)).Accepted.Should().Equal(tap.SerialNo);
        (await PostTapsAsync(_agent, Tap("SN-IN", _olim, At(12, 9, 6)))).Accepted.Should().ContainSingle("birinchi o'rnatma ham ishlaydi");

        var (phone2, _) = await _server.PairAsync(desktop2, installation2);
        var events2 = (await phone2.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0", Api.Json))!.Events;
        events2.Should().ContainSingle(e => e.EmployeeId == bekzod.Id).Which.DeviceId.Should().Be(deviceId);
        (await EventsAsync(_olim.Id)).Should().ContainSingle().Which.DeviceId.Should().Be(deviceId);

        // har o'rnatmada o'z qatori va nomi (v1 devices — o'rnatma bo'yicha)
        (await (await _server.AdminAsync(desktop2)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!
            .Should().ContainSingle(d => d.Id == deviceId).Which.Name.Should().Be("Darvoza");
        (await (await _server.AdminAsync(_desktop)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!
            .Should().ContainSingle(d => d.Id == deviceId).Which.Name.Should().Be("Kirish");

        // nomni o'zgartirish faqat o'z o'rnatmasida
        (await agent2.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto> { new("SN-IN", "Asosiy darvoza", TerminalMode.In, true) }, Api.Json))
            .EnsureSuccessStatusCode();
        (await (await _server.AdminAsync(desktop2)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Single(d => d.Id == deviceId).Name.Should().Be("Asosiy darvoza");
        (await (await _server.AdminAsync(_desktop)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Single(d => d.Id == deviceId).Name.Should().Be("Kirish");

        // 0.3.5: terminal qatorini /devices orqali uzib bo'lmaydi (409) — hech bir o'rnatmada o'zgarmaydi
        (await (await _server.AdminAsync(desktop2)).PostAsync(Api.Routes.DeactivateDevice(deviceId), null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await (await _server.AdminAsync(desktop2)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Single(d => d.Id == deviceId)
            .Should().Match<DeviceDto>(d => d.IsActive && d.IsTerminal);
        (await (await _server.AdminAsync(_desktop)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Single(d => d.Id == deviceId).IsActive.Should().BeTrue();
    }

    /// <summary>Telefon Id'si shu o'rnatmada terminal sifatida berilsa — rad (telefon qatori terminalga aylanmaydi).</summary>
    [Fact]
    public async Task Phone_id_in_the_same_installation_is_not_a_terminal()
    {
        var (_, phoneId) = await _server.PairAsync(_desktop, _installation, "Qorovul-1");
        var status = await _agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus,
            new List<TerminalStatusV2Dto> { new("SN-OUT", true, At(12, 9), null, 1, 1, 0, phoneId) }, Api.Json);
        await ProblemAsync(status, HttpStatusCode.BadRequest, ProblemCodes.Validation);
        (await (await _server.AdminAsync(_desktop)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Single(d => d.Id == phoneId).Name.Should().Be("Qorovul-1");
    }

    [Fact]
    public async Task Server_decides_type_by_terminal_mode()
    {
        // Faqat kirish / faqat chiqish — tugma va oxirgi holatdan qat'i nazar
        var r = await PostTapsAsync(_agent, Tap("SN-IN", _olim, At(12, 8)), Tap("SN-OUT", _olim, At(12, 17), "checkIn"));
        r.Accepted.Should().HaveCount(2);
        (await EventsAsync(_olim.Id)).Select(e => (e.Type, e.DeviceId)).Should().Equal((AttendanceType.In, _deviceIds["SN-IN"]), (AttendanceType.Out, _deviceIds["SN-OUT"]));

        // Tugma — xodim bosgani (oldin hech narsa yo'q bo'lsa ham Ketdi); tugmasiz — avtomatik
        await PostTapsAsync(_agent, Tap("SN-BTN", _sanjar, At(12, 12), "checkOut"), Tap("SN-BTN", _sanjar, At(12, 13)));
        (await EventsAsync(_sanjar.Id)).Select(e => e.Type).Should().Equal(AttendanceType.Out, AttendanceType.In);

        // Avtomatik — oxirgi voqea barcha manbalar bo'yicha (qo'lda Keldi → terminal Ketdi), keyin yana Keldi
        (await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(_sardor.Id, AttendanceType.In, At(12, 8), "qo'lda"), Api.Json))
            .EnsureSuccessStatusCode();
        await PostTapsAsync(_agent, Tap("SN-AUTO", _sardor, At(12, 18)));
        await PostTapsAsync(_agent, Tap("SN-AUTO", _sardor, At(13, 8)));
        (await EventsAsync(_sardor.Id)).Select(e => e.Type).Should().Equal(AttendanceType.In, AttendanceType.Out, AttendanceType.In);

        // Avtomatik, Ketdi unutilgan (ochiq Keldi 16 soatdan eski) — ertasi tanish yangi Keldi (A4: birinchisi «Tasdiqlash kerak»)
        await PostTapsAsync(_agent, Tap("SN-AUTO", _nodir, At(10, 8)), Tap("SN-AUTO", _nodir, At(11, 8)));
        (await EventsAsync(_nodir.Id)).Select(e => e.Type).Should().Equal(AttendanceType.In, AttendanceType.In);
    }

    /// <summary>
    /// F1: tur tanlanadigan yo'lda (avtomatik; tugma rejimida tugma bosilmagan) 2 daqiqa ichidagi ikkinchi yuz tanishi «Ketdi» bo'lmaydi —
    /// o'tkaziladi (xodimning har qanday turdagi, har qanday manbadan voqeasi). Bosilgan tugma va Kirish/Chiqish rejimi — A10 (bir tur).
    /// </summary>
    [Fact]
    public async Task Second_tap_within_two_minutes_is_skipped_when_the_terminal_picks_the_type()
    {
        // 08:00:00, 08:00:10 (o'tkaziladi), 18:00:00 → Keldi, Ketdi
        var (a1, a2, a3) = (Tap("SN-AUTO", _olim, At(12, 8)), Tap("SN-AUTO", _olim, At(12, 8, 0, 10)), Tap("SN-AUTO", _olim, At(12, 18)));
        var r = await PostTapsAsync(_agent, a1, a2, a3);
        r.Accepted.Should().Equal(a1.SerialNo, a3.SerialNo);
        r.Skipped.Should().Equal(a2.SerialNo);
        var olimEvents = await EventsAsync(_olim.Id);
        olimEvents.Select(e => e.Type).Should().Equal(AttendanceType.In, AttendanceType.Out);
        (await TapRowAsync("SN-AUTO", a2.SerialNo)).Should().Be((TapResult.Skipped, (Guid?)olimEvents[0].Id), "o'tkazilgan tanish — 08:00 Keldi'ga bog'langan");

        // Ikki terminal: avtomatik 08:00:00 va tugmasiz 08:01:00 → bitta Keldi
        var (b1, b2) = (Tap("SN-AUTO", _sanjar, At(12, 8)), Tap("SN-BTN", _sanjar, At(12, 8, 1)));
        r = await PostTapsAsync(_agent, b1, b2);
        (r.Accepted.Single(), r.Skipped.Single()).Should().Be((b1.SerialNo, b2.SerialNo));
        (await EventsAsync(_sanjar.Id)).Select(e => e.Type).Should().Equal(AttendanceType.In);

        // 08:00 va 08:03 — oynadan tashqari: Keldi, Ketdi
        await PostTapsAsync(_agent, Tap("SN-AUTO", _sardor, At(12, 8)), Tap("SN-AUTO", _sardor, At(12, 8, 3)));
        (await EventsAsync(_sardor.Id)).Select(e => e.Type).Should().Equal(AttendanceType.In, AttendanceType.Out);

        // Boshqa manba (qo'lda Keldi 08:00) — avtomatik tanish 08:01 o'tkaziladi; bosilgan tugma (Ketdi) 08:01:30 — yoziladi (A10 bir tur)
        (await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(_nodir.Id, AttendanceType.In, At(12, 8), "qo'lda"), Api.Json))
            .EnsureSuccessStatusCode();
        var (c1, c2) = (Tap("SN-AUTO", _nodir, At(12, 8, 1)), Tap("SN-BTN", _nodir, At(12, 8, 1, 30), "checkOut"));
        r = await PostTapsAsync(_agent, c1, c2);
        (r.Accepted.Single(), r.Skipped.Single()).Should().Be((c2.SerialNo, c1.SerialNo));
        var nodirEvents = await EventsAsync(_nodir.Id);
        nodirEvents.Select(e => e.Type).Should().Equal(AttendanceType.In, AttendanceType.Out);
        (await TapRowAsync("SN-AUTO", c1.SerialNo)).Should().Be((TapResult.Skipped, (Guid?)nodirEvents[0].Id), "qo'lda Keldi'ga bog'langan");
    }

    [Fact]
    public async Task Duplicate_window_applies_across_sources_and_taps_are_idempotent()
    {
        var first = Tap("SN-IN", _olim, At(12, 8));
        var otherDoor = Tap("SN-BTN", _olim, At(12, 8, 1), "checkIn");  // boshqa terminal, Keldi, 1 daqiqa — A10 takror
        var outSoon = Tap("SN-OUT", _olim, At(12, 8, 1, 30));            // boshqa tur — yoziladi
        var r = await PostTapsAsync(_agent, first, otherDoor, outSoon);
        r.Accepted.Should().Equal(first.SerialNo, outSoon.SerialNo);
        r.Skipped.Should().Equal(otherDoor.SerialNo);

        // Qo'lda Keldi, 1 daqiqadan keyin terminal Keldi — takror (manbalar orasida)
        (await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(_sanjar.Id, AttendanceType.In, At(12, 9), "qo'lda"), Api.Json))
            .EnsureSuccessStatusCode();
        (await PostTapsAsync(_agent, Tap("SN-IN", _sanjar, At(12, 9, 1)))).Skipped.Should().ContainSingle();

        // Qayta yuborish — idempotent (qabul qilingan ham, o'tkazilgan ham); noma'lum tabel — Unknown, yozilmaydi
        var stranger = new TapDto("SN-IN", 999, At(12, 10), "777");
        var again = await PostTapsAsync(_agent, first, otherDoor, outSoon, stranger);
        again.Duplicate.Should().BeEquivalentTo([first.SerialNo, otherDoor.SerialNo, outSoon.SerialNo]);
        again.Unknown.Should().Equal(999);
        again.Accepted.Should().BeEmpty();
        (await PostTapsAsync(_agent, stranger)).Unknown.Should().Equal([999L], "yozilmagan — xodim qo'shilgach qayta yuboriladi");

        var events = await EventsAsync(_olim.Id);
        events.Should().HaveCount(2);
        events[0].Id.Should().Be(TerminalV2Endpoints.TapEventId(_installation, "SN-IN", first.SerialNo, first.OccurredAt), "deterministik Id");
    }

    [Fact]
    public async Task Tap_without_face_match_is_skipped_and_not_recorded()
    {
        var noFace = Tap("SN-IN", _olim, At(12, 8)) with { FaceOk = false };
        (await PostTapsAsync(_agent, noFace)).Skipped.Should().Equal(noFace.SerialNo);
        (await PostTapsAsync(_agent, noFace)).Skipped.Should().Equal([noFace.SerialNo], "yozilmagan — takror emas, yana o'tkaziladi");
        (await EventsAsync(_olim.Id)).Should().BeEmpty();
    }

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];

    [Fact]
    public async Task V2_commands_accept_only_upload_face_from_desktop_and_agent_completes_it()
    {
        var upload = new CreateTerminalCommandRequest(TerminalCommandType.UploadFace, _olim.Id, Convert.ToBase64String(Jpeg));
        var created = await _bux.PostAsJsonAsync(ApiV2.Routes.TerminalCommands, upload, Api.Json);
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        var command = (await created.Content.ReadFromJsonAsync<TerminalCommandDto>(Api.Json))!;

        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.TerminalCommands, new CreateTerminalCommandRequest(TerminalCommandType.CaptureFace, _olim.Id), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.TerminalCommands, new CreateTerminalCommandRequest(TerminalCommandType.PushAll), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);
        (await _bux.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Rahbar", UserRole.Rahbar, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        var (rahbar, _) = await _server.LoginV2Async(_apiKey, "rahbar", "parol-123");
        await ProblemAsync(await rahbar.PostAsJsonAsync(ApiV2.Routes.TerminalCommands, upload, Api.Json), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await _desktop.GetAsync(ApiV2.Routes.TerminalCommands + "?pending=true"), HttpStatusCode.Forbidden);

        // Agent oladi (payload bilan), natija yozadi → yuz serverda
        var pending = (await _agent.GetFromJsonAsync<List<TerminalCommandDto>>(ApiV2.Routes.TerminalCommands + "?pending=true", Api.Json))!;
        pending.Should().ContainSingle(c => c.Id == command.Id && c.PayloadBase64 == Convert.ToBase64String(Jpeg));
        (await _agent.PostAsJsonAsync(ApiV2.Routes.TerminalCommandResult(command.Id), new TerminalCommandResultRequest(), Api.Json)).EnsureSuccessStatusCode();
        (await _bux.GetByteArrayAsync(ApiV2.Routes.EmployeeFace(_olim.Id))).Should().Equal(Jpeg);
        var audit = (await _bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?employeeId={_olim.Id}", Api.Json))!;
        audit.Items.Should().Contain(a => a.Action == "TerminalCommand.UploadFace" && a.UserLogin == "admin");
    }

    [Fact]
    public async Task V1_desktop_commands_get_426_after_migration_but_agent_keeps_working()
    {
        using var server = new TestServer(legacyDesktopSync: false);
        var (desktop, installation) = await server.RegisterAsync();
        var desktopKey = desktop.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).Single();
        var code = (await new ServerClient("http://localhost", desktopKey, await server.AdminHttpAsync(desktopKey)).CreateJoinCodeAsync(installation, ClientKind.Agent)).Code;
        var joined = await new ServerClient("http://localhost", null, server.CreateClient()).JoinAsync(installation, code, "Agent", ClientKind.Agent);
        var agent = server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, joined.ApiKey);

        (await desktop.PostAsJsonAsync(Api.Routes.TerminalCommands, new CreateTerminalCommandRequest(TerminalCommandType.PushAll), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.UpgradeRequired);
        (await desktop.GetAsync(Api.Routes.TerminalCommands)).StatusCode.Should().Be(HttpStatusCode.UpgradeRequired);
        (await agent.GetAsync(Api.Routes.TerminalCommands + "?pending=true")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Event_written_by_an_old_agent_via_v1_is_not_duplicated()
    {
        // O'tish davri: eski agent v1 /api/attendance/events bilan (o'z Id formulasi, shu qurilma) yozgan
        var legacy = new AttendanceEventDto(Guid.NewGuid(), _olim.Id, AttendanceType.In, At(12, 8, 0, 17), _deviceIds["SN-AUTO"]);
        (await _agent.PostAsJsonAsync(Api.Routes.Events, new List<AttendanceEventDto> { legacy }, Api.Json)).EnsureSuccessStatusCode();

        var same = Tap("SN-AUTO", _olim, At(12, 8, 0, 17));
        (await PostTapsAsync(_agent, same)).Duplicate.Should().Equal(same.SerialNo);
        (await EventsAsync(_olim.Id)).Should().ContainSingle().Which.Id.Should().Be(legacy.Id);

        // Keyingi tanish (Ketdi) — eski voqea avtomatik rejimda hisobga olinadi
        await PostTapsAsync(_agent, Tap("SN-AUTO", _olim, At(12, 18)));
        (await EventsAsync(_olim.Id)).Select(e => e.Type).Should().Equal(AttendanceType.In, AttendanceType.Out);
    }

    [Fact]
    public async Task Terminal_list_ownership_devices_and_permissions()
    {
        // Desktop — faqat o'qish: nom, rejim, holat, egasi
        var views = (await _bux.GetFromJsonAsync<List<TerminalViewDto>>(ApiV2.Routes.Terminals, Api.Json))!;
        views.Select(v => v.Config.Name).Should().Equal("Asosiy", "Chiqish", "Garaj", "Kirish");
        views.Single(v => v.Config.Serial == "SN-IN").Should().Match<TerminalViewDto>(v =>
            v.Config.Mode == TerminalMode.In && v.Config.Model == "DS-K1T343MX" && v.Status!.UsersCount == 4 && v.Status.DeviceId == _deviceIds["SN-IN"]
            && v.OwnerAgentName == "Agent (1-zavod)");

        // Devices nomi — Terminals.Name dan (birinchi holatdayoq); qayta nomlansa — ikkalasi
        await PostTapsAsync(_agent, Tap("SN-IN", _olim, At(12, 8)));
        (await _bux.GetFromJsonAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={_olim.Id}&date=2026-10-12", Api.Json))!
            .Events.Single().Source.Should().Be("Kirish");
        (await _agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>
        {
            new("SN-IN", "Old eshik", TerminalMode.In, true),
            new("SN-OUT", "Chiqish", TerminalMode.Out, true),
            new("SN-BTN", "Asosiy", TerminalMode.Button, true),
            new("SN-AUTO", "Garaj", TerminalMode.Auto, true),
        }, Api.Json)).EnsureSuccessStatusCode();
        var day = (await _bux.GetFromJsonAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={_olim.Id}&date=2026-10-12", Api.Json))!;
        day.Events.Single().Source.Should().Be("Old eshik");

        // Boshqa agent egalik qilingan seriyaga yoza olmaydi
        var agent2 = await JoinAgentAsync("Agent (2-zavod)");
        await ProblemAsync(await agent2.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto> { new("SN-IN", "Begona", TerminalMode.Auto, true) }, Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.TerminalOwned);
        await ProblemAsync(await agent2.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, new List<TapDto> { Tap("SN-IN", _olim, At(12, 9)) }, Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.TerminalOwned);
        await ProblemAsync(await agent2.PostAsJsonAsync(ApiV2.Routes.TerminalStatus,
            new List<TerminalStatusV2Dto> { new("SN-IN", true, null, null, 0, 0, null, Guid.NewGuid()) }, Api.Json), HttpStatusCode.Conflict, ProblemCodes.TerminalOwned);
        (await agent2.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto> { new("SN-2", "2-zavod", TerminalMode.Auto, true) }, Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK, "o'z terminali");
        // Agent ro'yxatni qisqartirsa — faqat o'zinikilar olib tashlanadi
        (await agent2.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>(), Api.Json)).EnsureSuccessStatusCode();
        (await _bux.GetFromJsonAsync<List<TerminalViewDto>>(ApiV2.Routes.Terminals, Api.Json))!.Should().HaveCount(4);

        // Validatsiya: nom takrori, uzun nom
        await ProblemAsync(await _agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>
            { new("A", "Eshik", TerminalMode.In, true), new("B", "ESHIK", TerminalMode.In, true) }, Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);
        await ProblemAsync(await _agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>
            { new("A", new string('x', ApiV2.MaxTerminalNameLength + 1), TerminalMode.In, true) }, Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);

        // Ruxsatlar: agent yo'llari — desktop kaliti 403, telefon tokeni 401 (v1 AuthFilter xatti-harakati o'zgarmaydi);
        // ro'yxat — sessiyasiz 401, Qorovul 403
        var (phone, _) = await _server.PairAsync(_desktop, _installation);
        foreach (var (client, status) in new[] { (_desktop, HttpStatusCode.Forbidden), (phone, HttpStatusCode.Unauthorized) })
        {
            await ProblemAsync(await client.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>(), Api.Json), status);
            await ProblemAsync(await client.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, new List<TapDto>(), Api.Json), status);
            await ProblemAsync(await client.PostAsJsonAsync(ApiV2.Routes.TerminalStatus, new List<TerminalStatusV2Dto>(), Api.Json), status);
        }
        await ProblemAsync(await _desktop.GetAsync(ApiV2.Routes.Terminals), HttpStatusCode.Unauthorized);
        (await _bux.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("qorovul", "Qorovul", UserRole.Qorovul, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        var (qorovul, _) = await _server.LoginV2Async(_apiKey, "qorovul", "parol-123");
        await ProblemAsync(await qorovul.GetAsync(ApiV2.Routes.Terminals), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
    }
}
