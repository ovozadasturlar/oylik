using System.Net;
using System.Net.Http.Json;
using System.Text;
using Oylik.Contracts;
using Oylik.Data.Sync;

namespace Oylik.Server.Tests;

/// <summary>
/// Bosqich 5 (reja-zanjir A): agent kaliti (CallerKind.Agent) ruxsatlari, terminal buyruqlari navbati, terminal holati,
/// xodim yuz rasmlari. Klient — haqiqiy <see cref="ServerClient"/> (agent va desktop shuni ishlatadi).
/// </summary>
public sealed class TerminalCommandsTests : IDisposable
{
    private readonly TestServer _server = new();

    /// <summary>JPEG boshlanishi (FF D8) bilan kichik "rasm".</summary>
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];
    private static readonly byte[] OtherJpeg = [0xFF, 0xD8, 0xFF, 0xE1, 9, 9, 9, 0xFF, 0xD9];

    public void Dispose() => _server.Dispose();

    private ServerClient Client(string? apiKey) => new("http://localhost", apiKey, _server.CreateClient());

    /// <summary>B4 (1b): desktop kaliti boshqaruv yo'llarida admin sessiyasi bilan.</summary>
    private async Task<ServerClient> DesktopAsync(string apiKey, Guid? installationId = null) =>
        new("http://localhost", apiKey, await _server.AdminHttpAsync(apiKey, installationId));

    private static string ApiKeyOf(HttpClient client) => client.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).Single();

    /// <summary>Asosiy desktop + xodim + agent kaliti (JOIN, Kind=Agent).</summary>
    private string _agentKey = "";
    private string _desktopKey = "";

    private async Task<(ServerClient Desktop, ServerClient Agent, Guid InstallationId, EmployeeDto Olim)> SetupAsync()
    {
        var (main, installationId) = await _server.RegisterAsync();
        var olim = TestServer.Employee("Олим ака") with { TabelNo = "1" };
        await TestServer.PutEmployeesAsync(main, olim);
        _desktopKey = ApiKeyOf(main);
        var desktop = await DesktopAsync(_desktopKey);
        var code = (await desktop.CreateJoinCodeAsync(installationId, ClientKind.Agent)).Code;
        var joined = await Client(null).JoinAsync(installationId, code, "Agent (1-zavod)", ClientKind.Agent);
        joined.TabelBase.Should().Be(0, "agent xodim yaratmaydi — tabel diapazoni olmaydi");
        _agentKey = joined.ApiKey;
        return (desktop, Client(joined.ApiKey), installationId, olim);
    }

    private static async Task<HttpStatusCode> StatusOf(Func<Task> call)
    {
        try
        {
            await call();
            return HttpStatusCode.OK;
        }
        catch (ServerException ex)
        {
            return ex.Status;
        }
    }

    [Fact]
    public async Task Agent_key_is_limited_to_its_endpoints()
    {
        var (desktop, agent, installationId, olim) = await SetupAsync();

        (await agent.GetEmployeesAsync(null)).Should().ContainSingle(e => e.Id == olim.Id);
        (await StatusOf(() => agent.GetPendingCommandsAsync())).Should().Be(HttpStatusCode.OK);
        (await StatusOf(() => agent.GetFaceAsync(olim.Id))).Should().Be(HttpStatusCode.OK, "yuz yo'q — null, xato emas");

        // Desktop'gina ishlari — agentga 403 (kalit to'g'ri, turi emas)
        (await StatusOf(() => agent.GetEventsAsync(0))).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOf(() => agent.GetDevicesAsync())).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOf(() => agent.CreateJoinCodeAsync(installationId))).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOf(() => agent.CreatePairingCodeAsync(installationId))).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOf(() => agent.CreateCommandAsync(new(TerminalCommandType.PushAll)))).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOf(() => agent.GetTerminalStatusAsync())).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOf(() => agent.VoidEventAsync(Guid.NewGuid(), "x"))).Should().Be(HttpStatusCode.Forbidden);

        // Agentnikilar — desktopga 403
        (await StatusOf(() => desktop.PutTerminalStatusAsync(Status()))).Should().Be(HttpStatusCode.Forbidden);
        (await StatusOf(() => desktop.PostCommandResultAsync(Guid.NewGuid(), new()))).Should().Be(HttpStatusCode.Forbidden);

        // Hub — agent kaliti bilan ham ulanadi (negotiate)
        using var hub = _server.CreateClient();
        hub.DefaultRequestHeaders.Authorization = new("Bearer", _agentKey);
        (await hub.PostAsync($"{Api.Routes.SyncHub}/negotiate?negotiateVersion=1", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Agent_put_creates_only_new_tabels_and_never_changes_existing_employees()
    {
        var (desktop, agent, _, olim) = await SetupAsync();
        var nodir = TestServer.Employee("Нодир") with { TabelNo = "7" };

        var result = await agent.PutEmployeeDtosAsync(
        [
            nodir,                                                    // yangi tabel — yaratiladi
            olim with { FullName = "Бошқа ном", IsActive = false },   // mavjud Id — e'tiborsiz
            TestServer.Employee("Сардор") with { TabelNo = "1" },     // band tabel — e'tiborsiz
            TestServer.Employee("Санжар"),                            // tabelsiz — e'tiborsiz
        ]);

        result.Should().Be(new PutEmployeesResult(1, 3));
        var list = await desktop.GetEmployeesAsync(null);
        list.Select(e => (e.FullName, e.TabelNo, e.IsActive)).Should().BeEquivalentTo([("Олим ака", "1", true), ("Нодир", "7", true)]);

        // Desktop kaliti uchun xulq o'zgarmadi (upsert)
        (await desktop.PutEmployeeDtosAsync([olim with { FullName = "Олим Каримов" }])).Should().Be(new PutEmployeesResult(1, 0));
    }

    [Fact]
    public async Task Capture_face_goes_desktop_to_agent_and_back_and_the_face_is_kept()
    {
        var (desktop, agent, _, olim) = await SetupAsync();

        var created = await desktop.CreateCommandAsync(new(TerminalCommandType.CaptureFace, olim.Id));
        created.Status.Should().Be(TerminalCommandStatus.Pending);

        var taken = await agent.GetPendingCommandsAsync();
        taken.Should().ContainSingle().Which.Should().Match<TerminalCommandDto>(c =>
            c.Id == created.Id && c.Status == TerminalCommandStatus.Running && c.EmployeeId == olim.Id);
        (await agent.GetPendingCommandsAsync()).Should().BeEmpty("olingan buyruq ikkinchi marta berilmaydi");
        (await desktop.GetCommandsAsync()).Single().Status.Should().Be(TerminalCommandStatus.Running);

        var done = await agent.PostCommandResultAsync(created.Id, new(ResultBase64: Convert.ToBase64String(Jpeg)));
        done.Status.Should().Be(TerminalCommandStatus.Done);
        done.ResultBase64.Should().BeNull("natija agentga qaytarilmaydi");
        (await agent.PostCommandResultAsync(created.Id, new(Error: "kech"))).Status.Should().Be(TerminalCommandStatus.Done, "takror — o'zgarishsiz");

        var seen = (await desktop.GetCommandsAsync()).Single();
        seen.Status.Should().Be(TerminalCommandStatus.Done);
        seen.ResultBase64.Should().Be(Convert.ToBase64String(Jpeg));
        seen.FinishedAt.Should().NotBeNull();

        (await desktop.GetFaceAsync(olim.Id))!.JpegBase64.Should().Be(Convert.ToBase64String(Jpeg));
        (await agent.GetFaceAsync(olim.Id))!.JpegBase64.Should().Be(Convert.ToBase64String(Jpeg), "PushAll uchun agent ham oladi");
    }

    [Fact]
    public async Task Upload_face_payload_reaches_only_the_agent_and_a_failure_keeps_no_face()
    {
        var (desktop, agent, _, olim) = await SetupAsync();

        var upload = await desktop.CreateCommandAsync(new(TerminalCommandType.UploadFace, olim.Id, Convert.ToBase64String(OtherJpeg)));
        upload.PayloadBase64.Should().BeNull("rasm desktopga qaytarilmaydi");
        var capture = await desktop.CreateCommandAsync(new(TerminalCommandType.CaptureFace, olim.Id));

        var taken = await agent.GetPendingCommandsAsync();
        taken.Select(c => c.Id).Should().Equal(upload.Id, capture.Id); // yaratilish tartibida
        taken[0].PayloadBase64.Should().Be(Convert.ToBase64String(OtherJpeg));

        (await agent.PostCommandResultAsync(capture.Id, new(Error: "Yuz topilmadi"))).Status.Should().Be(TerminalCommandStatus.Failed);
        (await desktop.GetFaceAsync(olim.Id)).Should().BeNull("muvaffaqiyatsiz — yuz yozilmaydi");

        await agent.PostCommandResultAsync(upload.Id, new());
        (await desktop.GetFaceAsync(olim.Id))!.JpegBase64.Should().Be(Convert.ToBase64String(OtherJpeg), "UploadFace Done — payload yuz bo'ladi");
        var list = await desktop.GetCommandsAsync();
        list.Single(c => c.Id == capture.Id).Error.Should().Be("Yuz topilmadi");
        list.Should().OnlyContain(c => c.PayloadBase64 == null);
    }

    [Fact]
    public async Task Commands_are_validated()
    {
        var (desktop, _, _, olim) = await SetupAsync();
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

        (await StatusOf(() => desktop.CreateCommandAsync(new(TerminalCommandType.CaptureFace)))).Should().Be(HttpStatusCode.BadRequest);
        (await StatusOf(() => desktop.CreateCommandAsync(new(TerminalCommandType.DeleteUser, Guid.NewGuid())))).Should().Be(HttpStatusCode.BadRequest);
        (await StatusOf(() => desktop.CreateCommandAsync(new(TerminalCommandType.UploadFace, olim.Id, B64("rasm emas"))))).Should().Be(HttpStatusCode.BadRequest);
        (await StatusOf(() => desktop.CreateCommandAsync(new(TerminalCommandType.SetMode, PayloadBase64: B64("maybe"))))).Should().Be(HttpStatusCode.BadRequest);
        (await StatusOf(() => desktop.CreateCommandAsync(new((TerminalCommandType)99)))).Should().Be(HttpStatusCode.BadRequest);

        (await desktop.CreateCommandAsync(new(TerminalCommandType.SetMode, PayloadBase64: B64("true")))).Status.Should().Be(TerminalCommandStatus.Pending);
        (await desktop.CreateCommandAsync(new(TerminalCommandType.PushAll))).EmployeeId.Should().BeNull();
        (await desktop.CreateCommandAsync(new(TerminalCommandType.WipeUsers))).Type.Should().Be(TerminalCommandType.WipeUsers);
    }

    [Fact]
    public async Task Unfinished_capture_expires_so_the_camera_does_not_fire_later()
    {
        var (desktop, agent, _, olim) = await SetupAsync();
        var capture = await desktop.CreateCommandAsync(new(TerminalCommandType.CaptureFace, olim.Id));
        var push = await desktop.CreateCommandAsync(new(TerminalCommandType.PushAll));

        _server.Clock.Advance(TerminalEndpoints.CaptureExpiry + TimeSpan.FromSeconds(1)); // agent oflayn edi

        (await agent.GetPendingCommandsAsync()).Select(c => c.Id).Should().Equal([push.Id], "eskirgan CaptureFace berilmaydi");
        var list = await desktop.GetCommandsAsync();
        list.Single(c => c.Id == capture.Id).Status.Should().Be(TerminalCommandStatus.Failed);

        _server.Clock.Advance(TerminalEndpoints.RunningTimeout + TimeSpan.FromSeconds(1)); // agent olib, javob bermadi
        (await desktop.GetCommandsAsync()).Single(c => c.Id == push.Id).Status.Should().Be(TerminalCommandStatus.Failed);
    }

    [Fact]
    public async Task Desktop_follows_commands_changed_since_a_server_time()
    {
        var (desktop, agent, _, olim) = await SetupAsync();
        var first = await desktop.CreateCommandAsync(new(TerminalCommandType.PushAll));
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        var cursor = _server.Clock.GetUtcNow();
        var second = await desktop.CreateCommandAsync(new(TerminalCommandType.DeleteUser, olim.Id));

        (await desktop.GetCommandsAsync(cursor)).Select(c => c.Id).Should().Equal(second.Id);
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        var later = _server.Clock.GetUtcNow();
        await agent.GetPendingCommandsAsync(); // ikkalasi Running
        (await desktop.GetCommandsAsync(later)).Select(c => c.Id).Should().Equal(first.Id, second.Id);
    }

    // ---------- Terminal voqealari: DeviceId va Devices'dagi terminal qatori ----------

    private HttpClient KeyClient(string apiKey)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        return http;
    }

    private static AttendanceEventDto Tap(Guid employeeId, int hour, Guid? deviceId) =>
        new(Guid.NewGuid(), employeeId, AttendanceType.In, new DateTimeOffset(2026, 10, 12, hour, 0, 0, TimeSpan.FromHours(5)), deviceId);

    private static async Task PostAsync(HttpClient http, params AttendanceEventDto[] events) =>
        (await http.PostAsJsonAsync(Api.Routes.Events, events.ToList(), Api.Json)).EnsureSuccessStatusCode();

    [Fact]
    public async Task Agent_events_keep_the_terminal_device_id_and_the_terminal_appears_in_devices()
    {
        var (desktop, _, _, olim) = await SetupAsync();
        var terminalId = Guid.NewGuid(); // DeviceId'ni agent beradi (server formulani bilmaydi); nom — Terminals.Name dan
        var agentHttp = KeyClient(_agentKey);
        (await agentHttp.PutAsJsonAsync(Contracts.V2.ApiV2.Routes.Terminals,
            new List<Contracts.V2.TerminalConfigDto> { new("DS-TEST-0001", "Asosiy eshik", Contracts.V2.TerminalMode.Auto, true) }, Api.Json)).EnsureSuccessStatusCode();
        (await agentHttp.PostAsJsonAsync(Contracts.V2.ApiV2.Routes.TerminalStatus,
            new List<Contracts.V2.TerminalStatusV2Dto> { new("DS-TEST-0001", true, null, null, 1, 1, 0, terminalId) }, Api.Json)).EnsureSuccessStatusCode();

        var first = Tap(olim.Id, 8, terminalId);
        await PostAsync(KeyClient(_agentKey), first);
        var second = Tap(olim.Id, 9, terminalId);
        await PostAsync(KeyClient(_agentKey), second, first); // takror — idempotent

        var events = (await desktop.GetEventsAsync(0)).Events;
        events.Should().HaveCount(2).And.OnlyContain(e => e.DeviceId == terminalId, "terminal voqeasi — «Qo'lda» emas");
        var devices = await desktop.GetDevicesAsync();
        devices.Should().ContainSingle(d => d.Id == terminalId).Which.Name.Should().Be("Asosiy eshik");
        devices.Single(d => d.Id == terminalId).IsActive.Should().BeTrue();

        // Terminal qatori telefon tokeni emas — Bearer bilan kirib bo'lmaydi (TokenHash hech bir token xeshiga teng emas)
        using var bearer = _server.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new("Bearer", "terminal:" + terminalId.ToString("N"));
        (await bearer.PostAsJsonAsync(Api.Routes.Events, new List<AttendanceEventDto> { Tap(olim.Id, 10, null) }, Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Agent_without_status_gets_a_default_terminal_name_and_null_device_stays_null()
    {
        var (desktop, _, _, olim) = await SetupAsync();
        var terminalId = Guid.NewGuid();

        await PostAsync(KeyClient(_agentKey), Tap(olim.Id, 8, terminalId), Tap(olim.Id, 9, null));

        var events = (await desktop.GetEventsAsync(0)).Events;
        events.Select(e => e.DeviceId).Should().BeEquivalentTo(new Guid?[] { terminalId, null });
        (await desktop.GetDevicesAsync()).Should().ContainSingle(d => d.Id == terminalId).Which.Name.Should().Be(TerminalDevices.DefaultName);
    }

    [Fact]
    public async Task Desktop_events_stay_manual_phone_events_keep_phone_id_and_agent_cannot_borrow_a_phone_id()
    {
        var (desktop, _, installationId, olim) = await SetupAsync();
        var code = await desktop.CreatePairingCodeAsync(installationId);
        var pair = await (await _server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice,
            new PairDeviceRequest(installationId, code.Code, "Qorovul-1"), Api.Json)).Content.ReadFromJsonAsync<PairDeviceResponse>(Api.Json);
        var phone = _server.Bearer(pair!.DeviceToken);

        var fromDesktop = Tap(olim.Id, 8, Guid.NewGuid());       // desktop yuborgan DeviceId e'tiborsiz — qo'lda
        var fromPhone = Tap(olim.Id, 9, Guid.NewGuid());         // telefon: tokendagi Id
        var agentBorrow = Tap(olim.Id, 10, pair.DeviceId);       // agent telefon Id'sini ishlata olmaydi
        await PostAsync(KeyClient(_desktopKey), fromDesktop);
        await PostAsync(phone, fromPhone);
        await PostAsync(KeyClient(_agentKey), agentBorrow);

        var events = (await desktop.GetEventsAsync(0)).Events.ToDictionary(e => e.Id);
        events[fromDesktop.Id].DeviceId.Should().BeNull();
        events[fromPhone.Id].DeviceId.Should().Be(pair.DeviceId);
        events[agentBorrow.Id].DeviceId.Should().BeNull();
        (await desktop.GetDevicesAsync()).Should().ContainSingle("faqat telefon — terminal qatori yaratilmadi");
    }

    /// <summary>Tiklash: agent terminaldan olgan yuzni yozadi — faqat serverda yuz yo'q bo'lsa; bor bo'lsa ustiga yozilmaydi (200, mavjud).</summary>
    [Fact]
    public async Task Agent_face_put_saves_only_when_the_server_has_no_face()
    {
        var (desktop, agent, _, olim) = await SetupAsync();
        var nodir = TestServer.Employee("Нодир") with { TabelNo = "2" };
        await TestServer.PutEmployeesAsync(KeyClient(_desktopKey), nodir);

        var saved = await agent.PutFaceAsync(olim.Id, Jpeg);
        saved.JpegBase64.Should().Be(Convert.ToBase64String(Jpeg), "yuz yo'q edi — saqlandi");
        (await desktop.GetFaceAsync(olim.Id))!.JpegBase64.Should().Be(Convert.ToBase64String(Jpeg));

        _server.Clock.Advance(TimeSpan.FromMinutes(5));
        var kept = await agent.PutFaceAsync(olim.Id, OtherJpeg);
        kept.JpegBase64.Should().Be(Convert.ToBase64String(Jpeg), "agent mavjud yuz ustiga yozmaydi");
        kept.UpdatedAt.Should().Be(saved.UpdatedAt, "o'zgarmadi");
        (await agent.GetFaceAsync(olim.Id))!.JpegBase64.Should().Be(Convert.ToBase64String(Jpeg), "GetFace agent uchun avvalgidek");

        await desktop.PutFaceAsync(nodir.Id, Jpeg);
        (await agent.PutFaceAsync(nodir.Id, OtherJpeg)).JpegBase64.Should().Be(Convert.ToBase64String(Jpeg), "desktop yozgan yuz ham saqlanadi");
        (await desktop.PutFaceAsync(nodir.Id, OtherJpeg)).JpegBase64.Should().Be(Convert.ToBase64String(OtherJpeg), "desktop avvalgidek ustiga yozadi");

        (await StatusOf(() => agent.PutFaceAsync(Guid.NewGuid(), Jpeg))).Should().Be(HttpStatusCode.NotFound);
        (await StatusOf(() => agent.PutFaceAsync(olim.Id, [1, 2, 3]))).Should().Be(HttpStatusCode.BadRequest);
    }

    private static TerminalStatusDto Status() =>
        new(true, "DS-TEST-0001", "http://192.168.1.64", "DS-K1T343MX", null, DateTimeOffset.UtcNow, 12, [1, 7], "1-zavod", "0.5.0");

    [Fact]
    public async Task Terminal_status_written_by_the_agent_is_read_by_the_desktop()
    {
        var (desktop, agent, _, _) = await SetupAsync();
        (await desktop.GetTerminalStatusAsync()).Should().BeEmpty("agent hali yozmagan");

        var written = await agent.PutTerminalStatusAsync(Status() with { ReportedAt = DateTimeOffset.MinValue, AgentId = Guid.NewGuid() });
        written.ReportedAt.Should().Be(_server.Clock.GetUtcNow(), "vaqtni server qo'yadi");
        written.AgentId.Should().NotBeNull("AgentId ni server qo'yadi (soxtasi e'tiborsiz)");

        var read = (await desktop.GetTerminalStatusAsync()).Should().ContainSingle().Subject;
        read.AgentId.Should().Be(written.AgentId);
        read.Serial.Should().Be("DS-TEST-0001");
        read.FacedTabels.Should().Equal(1, 7);
        read.UserCount.Should().Be(12);
        read.ReportedAt.Should().Be(_server.Clock.GetUtcNow());

        await agent.PutTerminalStatusAsync(Status() with { Online = false, Error = "Terminal topilmadi", FacedTabels = [] });
        (await desktop.GetTerminalStatusAsync()).Should().ContainSingle("o'sha agent — o'sha qator")
            .Which.Should().Match<TerminalStatusDto>(s => !s.Online && s.Error == "Terminal topilmadi");
    }

    /// <summary>Ko'p-zavod: ikkinchi agent (2-zavod terminali) — o'z holati, o'z buyruqlari.</summary>
    private async Task<ServerClient> SecondAgentAsync(ServerClient desktop, Guid installationId)
    {
        var code = (await desktop.CreateJoinCodeAsync(installationId, ClientKind.Agent)).Code;
        return Client((await Client(null).JoinAsync(installationId, code, "Agent (2-zavod)", ClientKind.Agent)).ApiKey);
    }

    [Fact]
    public async Task Two_agents_keep_separate_statuses()
    {
        var (desktop, agent1, installationId, _) = await SetupAsync();
        var agent2 = await SecondAgentAsync(desktop, installationId);

        var a1 = await agent1.PutTerminalStatusAsync(Status() with { AgentName = "1-zavod", Serial = "DS-A" });
        var a2 = await agent2.PutTerminalStatusAsync(Status() with { AgentName = "2-zavod", Serial = "DS-B", FacedTabels = [3] });
        a1.AgentId.Should().NotBe(a2.AgentId!.Value);
        await agent1.PutTerminalStatusAsync(Status() with { AgentName = "1-zavod", Serial = "DS-A", Online = false });

        var list = await desktop.GetTerminalStatusAsync();
        list.Select(s => (s.AgentId, s.Serial, s.Online)).Should().Equal((a1.AgentId, "DS-A", false), (a2.AgentId, "DS-B", true));
    }

    [Fact]
    public async Task Targeted_command_goes_only_to_its_agent_and_untargeted_to_the_first_taker()
    {
        var (desktop, agent1, installationId, olim) = await SetupAsync();
        var agent2 = await SecondAgentAsync(desktop, installationId);
        var id2 = (await agent2.PutTerminalStatusAsync(Status() with { AgentName = "2-zavod" })).AgentId!.Value;

        var forTwo = await desktop.CreateCommandAsync(new(TerminalCommandType.CaptureFace, olim.Id, TargetAgentId: id2));
        forTwo.TargetAgentId.Should().Be(id2);
        var anyone = await desktop.CreateCommandAsync(new(TerminalCommandType.PushAll));

        (await agent1.GetPendingCommandsAsync()).Select(c => c.Id).Should().Equal([anyone.Id], "2-zavodniki 1-zavod terminalida yonmaydi");
        (await agent2.GetPendingCommandsAsync()).Select(c => c.Id).Should().Equal([forTwo.Id], "nishonsizni 1-agent olib bo'lgan");

        (await StatusOf(() => agent1.PostCommandResultAsync(forTwo.Id, new(Error: "x")))).Should().Be(HttpStatusCode.NotFound,
            "boshqa agent olgan buyruqqa natija yozilmaydi");
        (await agent2.PostCommandResultAsync(forTwo.Id, new(ResultBase64: Convert.ToBase64String(Jpeg)))).Status.Should().Be(TerminalCommandStatus.Done);

        (await StatusOf(() => desktop.CreateCommandAsync(new(TerminalCommandType.PushAll, TargetAgentId: Guid.NewGuid()))))
            .Should().Be(HttpStatusCode.BadRequest, "noma'lum agent");
        var (other, _) = await _server.RegisterAsync("Boshqa");
        var otherDesktop = await DesktopAsync(ApiKeyOf(other));
        (await StatusOf(() => otherDesktop.CreateCommandAsync(new(TerminalCommandType.PushAll, TargetAgentId: id2))))
            .Should().Be(HttpStatusCode.BadRequest, "boshqa o'rnatma agenti");
    }

    [Fact]
    public async Task Desktop_since_cursor_uses_the_server_updated_at()
    {
        var (desktop, agent, _, _) = await SetupAsync();
        var created = await desktop.CreateCommandAsync(new(TerminalCommandType.PushAll));
        created.UpdatedAt.Should().Be(_server.Clock.GetUtcNow());
        _server.Clock.Advance(TimeSpan.FromSeconds(5));
        await agent.GetPendingCommandsAsync();

        var changed = (await desktop.GetCommandsAsync(created.UpdatedAt!.Value.AddTicks(1))).Should().ContainSingle().Subject;
        changed.UpdatedAt.Should().Be(_server.Clock.GetUtcNow());
        (await desktop.GetCommandsAsync(changed.UpdatedAt!.Value.AddTicks(1))).Should().BeEmpty();
    }

    [Fact]
    public async Task Desktop_can_store_a_face_for_its_own_employee_only()
    {
        var (desktop, _, _, olim) = await SetupAsync();
        (await desktop.PutFaceAsync(olim.Id, Jpeg)).JpegBase64.Should().Be(Convert.ToBase64String(Jpeg));
        (await desktop.GetFaceAsync(olim.Id))!.UpdatedAt.Should().Be(_server.Clock.GetUtcNow());
        (await StatusOf(() => desktop.PutFaceAsync(Guid.NewGuid(), Jpeg))).Should().Be(HttpStatusCode.NotFound);
        (await StatusOf(() => desktop.PutFaceAsync(olim.Id, [1, 2, 3]))).Should().Be(HttpStatusCode.BadRequest);

        // Boshqa o'rnatma bu xodimning yuzini ko'rmaydi
        var (other, _) = await _server.RegisterAsync("Boshqa");
        (await (await DesktopAsync(ApiKeyOf(other))).GetFaceAsync(olim.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Old_desktop_join_without_kind_still_gets_a_desktop_key_and_a_tabel_range()
    {
        var (main, installationId) = await _server.RegisterAsync();
        var desktop = await DesktopAsync(ApiKeyOf(main));
        await Client(null).JoinAsync(installationId, (await desktop.CreateJoinCodeAsync(installationId, ClientKind.Agent)).Code, "Agent", ClientKind.Agent);

        // Eski klient — JSON'da Kind yo'q
        var code = (await desktop.CreateJoinCodeAsync(installationId)).Code;
        var res = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new { installationId, code, name = "2-zavod" }, Api.Json);
        res.EnsureSuccessStatusCode();
        var second = (await res.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!;
        second.TabelBase.Should().Be(1_000_001, "agent join sayt raqamini band qilmagan");
        (await (await DesktopAsync(second.ApiKey, installationId)).GetDevicesAsync()).Should().BeEmpty("desktop kaliti (+ sessiya) — to'liq ruxsat");
    }
}
