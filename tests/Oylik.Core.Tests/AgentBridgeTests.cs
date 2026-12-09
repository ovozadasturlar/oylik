using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Oylik.Contracts;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;

namespace Oylik.Core.Tests;

/// <summary>
/// Bosqich 5 (zanjir): agent sikli — soxta server (IAgentServer) + soxta Hikvision ISAPI + haqiqiy agent.db (SQLite).
/// Xodimlar pull → terminal; terminal voqealari → Keldi/Ketdi agentda → outbox → server; buyruqlar; holat hisoboti; import.
/// </summary>
public sealed class AgentBridgeTests : IAsyncLifetime
{
    private const string TerminalUrl = "http://192.0.2.10";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-bridge-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = TestClock.Default();
    private readonly FakeServer _server = new();
    private readonly FakeTerminal _terminal = new();
    private AgentStore _store = null!;

    private static readonly Guid Olim = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Sanjar = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _store = new AgentStore(Path.Combine(_root, "agent.db"));
        await _store.OpenAsync();
        // Bosqich 8: sozlama agent.json (server manzili, terminal — seriya hali bilinmaydi) + agent.secrets (kalit, parol); holat agent.db da.
        _store.Secrets.SetServerApiKey("agent-key");
        _store.Secrets.SetTerminalPassword(TerminalConfig.KeyOf("", TerminalUrl), "pass");
        await _store.SaveConfigAsync(c => c.WithServer(null, "http://server.test").WithTerminal(new TerminalConfig { Url = TerminalUrl, Mode = TerminalMode.Auto }));
        await _store.UpdateStateAsync(s =>
        {
            s.InstallationId = Guid.NewGuid();
            s.RealtimeEnabled = false; // testda hub yo'q
        });
        _server.Employees.Add(new EmployeeDto(Olim, "Олим ака", null, true, _clock.Now.AddDays(-1), null, "1"));
        _server.Employees.Add(new EmployeeDto(Sanjar, "Санжар", null, false, _clock.Now.AddDays(-1), null, "2"));
        _server.Clock = _clock;
        _terminal.Now = () => _clock.Now;
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    /// <summary>Bosqich 8: manzil → soxta terminal (standart <see cref="_terminal"/> — TerminalUrl; qo'shimchalar AddTerminal bilan).</summary>
    private readonly Dictionary<string, FakeTerminal> _terminals = [];

    private FakeTerminal TerminalFor(string url) => _terminals.GetValueOrDefault(HikTerminalClient.NormalizeUrl(url)) ?? _terminal;

    /// <summary>Testlar mashina zonasiga bog'liq bo'lmasin — <see cref="At(int, int)"/> kabi +05:00.</summary>
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test +05", TimeSpan.FromHours(5), "Test +05", "Test +05");

    private AgentBridge Bridge(AgentBridgeOptions? options = null, List<string>? log = null) => new(_store, _clock,
        (options ?? new AgentBridgeOptions()) with { LocalZone = options?.LocalZone ?? Zone },
        serverFactory: _ => _server,
        terminalFactory: (url, pass) => new HikTerminalClient(url, "admin", pass, new HttpClient(TerminalFor(url))),
        discover: (_, _, _) => Task.FromResult<string?>(null),
        realtime: new RealtimeChannel(),
        log: log is null ? null : log.Add);

    private DateTimeOffset At(int hour, int minute = 0) => new(2026, 10, 9, hour, minute, 0, TimeSpan.FromHours(5));

    /// <summary>Faol terminal kursori — seriya bo'yicha (birinchi ulanishda manzil kalitidan seriyaga ko'chadi).</summary>
    private Task<long> Cursor() => _store.GetCursorAsync(FakeTerminal.Serial);

    // ---------- Xodimlar: server → terminal ----------

    [Fact]
    public async Task Employees_are_pulled_from_server_and_written_to_terminal_then_only_changes()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 4, 2 };
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(jpeg), _clock.Now.AddDays(-1));
        using var bridge = Bridge();
        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        tick.EmployeesPulled.Should().Be(2);
        tick.EmployeesWritten.Should().Be(1, "faol xodim yoziladi; nofaol — terminalga umuman yozilmaydi");
        _terminal.Users["1"].Should().Be(("Олим ака", true));
        _terminal.Users.Should().NotContainKey("2", "nofaol xodim terminalda bo'lmaydi (§3)");
        _terminal.Faces["1"].Should().Equal(jpeg, "yangi terminalga birinchi yozuvda serverdagi yuz ham ketadi");
        _store.State.EmployeesSyncedAt.Should().Be(_clock.Now.AddDays(-1).ToUniversalTime());
        _store.Config.Terminals.Single().Serial.Should().Be(FakeTerminal.Serial, "seriya aniqlanib agent.json ga yozildi");
        _store.Secrets.GetTerminalPassword(FakeTerminal.Serial).Should().Be("pass", "parol manzil kalitidan seriya kalitiga ko'chdi");
        var marks = await _store.GetTerminalMarksAsync(FakeTerminal.Serial);
        marks[Olim].WrittenSignature.Should().NotBeNull("belgi terminal bo'yicha");
        marks[Olim].FaceWrittenAt.Should().Be(_clock.Now.AddDays(-1));

        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EmployeesPulled.Should().Be(0, "turtki/interval yo'q — pull yo'q");
        tick.EmployeesWritten.Should().Be(0, "o'zgarish yo'q — terminalga yozilmaydi");

        // Server: ism o'zgardi → xavfsizlik ritmi (5 daq) kelganda pull → faqat shu xodim yoziladi.
        _server.Employees[0] = _server.Employees[0] with { FullName = "Олим Каримов", UpdatedAt = _clock.Now };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        tick = await bridge.TickAsync();
        tick.EmployeesPulled.Should().Be(1);
        tick.EmployeesWritten.Should().Be(1);
        _terminal.Users["1"].Name.Should().Be("Олим Каримов");

        // Sozlama saqlandi (StateChanged) → keyingi tick darhol pull qiladi.
        await _store.UpdateStateAsync(s => s.Language = "ru");
        _server.Employees.Add(new EmployeeDto(Guid.NewGuid(), "Нодир", null, true, _clock.Now, null, "3"));
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1);
        _terminal.Users.Should().ContainKey("3");

        // Xodim nofaol bo'ldi → terminaldan o'chadi (yuzi bilan); qayta faollashsa — qaytadan yoziladi.
        _server.Employees[0] = _server.Employees[0] with { IsActive = false, UpdatedAt = _clock.Now.AddMinutes(1) };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1, "o'chirish ham yozuv");
        _terminal.Users.Should().NotContainKey("1");
        _terminal.Faces.Should().NotContainKey("1");
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(0, "o'chirilgan — takror o'chirilmaydi");
    }

    // ---------- Voqealar: terminal → XOM TANISH → server (qaror serverda) ----------

    [Fact]
    public async Task Terminal_events_become_raw_taps_and_unknown_ones_are_resent_after_import()
    {
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8, 0), null));
        _terminal.Events.Add((2, "1", At(8, 1), null)); // bir kelishdagi takror — agent HAL QILMAYDI, server A10 bilan
        _terminal.Events.Add((3, "1", At(17, 0), null));
        _terminal.Events.Add((4, "9", At(9, 0), null)); // serverda yo'q tabel → Unknown, outbox'da qoladi
        _terminal.Events.Add((5, "2", At(9, 0), "checkOut")); // tugma holati xom holda ketadi (nofaol xodim — server hal qiladi)
        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(5, "hamma voqea xom tanish sifatida outbox'ga");
        tick.EventsSent.Should().Be(4, "4 ta yetkazildi (Accepted), 1 ta Unknown");
        tick.TapsUnknown.Should().Be(1);
        (await Cursor()).Should().Be(5, "kursor noma'lum tabel voqeasidan ham o'tadi — tanish outbox'da");
        _server.TerminalPuts.Should().Be(1, "avval PUT terminals");
        _server.TerminalStatuses.Should().ContainKey(FakeTerminal.Serial, "keyin status — taps'dan oldin");
        _server.Taps.Select(t => (t.SerialNo, t.EmployeeNo, t.ButtonStatus)).Should().Equal((1L, "1", null), (2L, "1", null), (5L, "2", "checkOut"), (3L, "1", null));
        _server.Taps.All(t => t.TerminalSerial == FakeTerminal.Serial && t.FaceOk).Should().BeTrue();
        bridge.Status.TodayEvents.Should().Be(4, "qabul qilinganlar");
        var unknown = (await _store.GetUnsentTapsAsync(10)).Should().ContainSingle().Subject;
        unknown.SerialNo.Should().Be(4);
        unknown.Outcome.Should().Be(TapOutcome.Unknown);
        unknown.Attempts.Should().Be(1);
        log.Should().Contain(l => l.Contains("1 ta noma'lum tabel"));

        // Qayta tick — takror yuborilmaydi, Unknown ham (xodim hali yo'q).
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(0);
        tick.EventsSent.Should().Be(0);
        _server.TapResponses.Should().HaveCount(1, "Unknown xodim kelmaguncha qayta urinilmaydi");

        // Server yo'q — outbox'da qoladi, server qaytganda ketadi.
        _server.Down = true;
        _terminal.Events.Add((6, "1", At(19, 0), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(0);
        tick.ServerError.Should().NotBeNull();
        bridge.Status.SyncError.Should().NotBeNull();
        (await _store.GetUnsentTapsAsync(10)).Should().HaveCount(2);

        _server.Down = false;
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsSent.Should().Be(1);
        tick.ServerError.Should().BeNull();
        _server.Taps.Should().HaveCount(5);

        // Tabel 9 serverda paydo bo'ldi → pull → Unknown tanish qayta yuboriladi va qabul qilinadi.
        _server.Employees.Add(new EmployeeDto(Guid.NewGuid(), "Тўққиз", null, true, _clock.Now, null, "9"));
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        tick = await bridge.TickAsync();
        tick.EmployeesPulled.Should().Be(1);
        tick.EventsSent.Should().Be(1, "Unknown qayta yuborildi");
        tick.TapsUnknown.Should().Be(0);
        _server.Taps.Should().HaveCount(6).And.Contain(t => t.SerialNo == 4 && t.EmployeeNo == "9");
        (await _store.GetUnsentTapsAsync(10)).Should().BeEmpty();
    }

    /// <summary>
    /// Voqea Id ESKI desktop importi (16.11 build, PayrollService.Terminal.cs: <c>hik-event:{deviceId}:{SerialNo}</c>,
    /// deviceId = <c>hik-terminal:{seriya}</c>) bilan bir xil — serverga DeviceId shu formuladan ketadi (server formulani bilmaydi);
    /// eski formula shu yerda alohida yozilgan + qo'lda hisoblangan Guid: formula o'zgarsa test tushadi.
    /// </summary>
    [Fact]
    public void EventId_and_DeviceId_match_legacy_desktop_import_formula()
    {
        static Guid LegacyGuid(string key) => new(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(key)));
        var legacyDeviceId = LegacyGuid("hik-terminal:DS-DEMO-0001");
        var legacyEventId = LegacyGuid($"hik-event:{legacyDeviceId}:7");

        AgentAttendance.DeviceId("DS-DEMO-0001").Should().Be(legacyDeviceId).And.Be(Guid.Parse("fa1fc738-4840-91d9-71a2-4d0dc13c7b3d"));
        AgentAttendance.EventId("DS-DEMO-0001", 7).Should().Be(legacyEventId).And.Be(Guid.Parse("18645e4c-8441-9801-7e76-3f802d210f51"));
        AgentAttendance.EventId("DS-DEMO-0001", 8).Should().NotBe(legacyEventId);

        // Takroriy tabel (ko'p-zavod to'qnashuvi) — ikkalasi ham indeksdan chiqadi, log uchun ro'yxat.
        var olim = new AgentEmployee { Id = Olim, TabelNo = 1, FullName = "Олим", IsActive = true };
        var sanjar = new AgentEmployee { Id = Sanjar, TabelNo = 2, FullName = "Санжар", IsActive = true };
        var (index, duplicates) = AgentAttendance.IndexByTabel([olim, sanjar, new AgentEmployee { Id = Guid.NewGuid(), TabelNo = 1, FullName = "Boshqa", IsActive = true }]);
        index.Keys.Should().Equal(2);
        duplicates.Should().Equal(1);

        // Rejim → API v2 (qiymatlar bir xil tartibda); PUT terminals faqat seriyasi ma'lumlar bilan.
        AgentAttendance.ToV2Mode(TerminalMode.Out).Should().Be(Oylik.Contracts.V2.TerminalMode.Out);
        var dtos = AgentAttendance.ToTerminalDtos(new AgentConfig
        {
            Terminals = [new TerminalConfig { Serial = "S1", Name = "A", Url = "192.0.2.1", Mode = TerminalMode.In }, new TerminalConfig { Name = "B", Url = "192.0.2.2" }],
        });
        dtos.Should().ContainSingle().Which.Should().BeEquivalentTo(new Oylik.Contracts.V2.TerminalConfigDto("S1", "A", Oylik.Contracts.V2.TerminalMode.In, true, null, null, "192.0.2.1"));
    }

    private static DateTimeOffset At(int hour, int minute, int second) => new(2026, 10, 9, hour, minute, second, TimeSpan.FromHours(5));

    // ---------- Buyruqlar ----------

    [Fact]
    public async Task Commands_are_executed_on_the_terminal_and_results_posted()
    {
        using var bridge = Bridge();
        await bridge.TickAsync(); // xodimlar terminalga yozildi
        var jpeg = new byte[] { 0xFF, 0xD8, 1, 2, 3 };

        var upload = Cmd(TerminalCommandType.UploadFace, Olim, Convert.ToBase64String(jpeg));
        var delete = Cmd(TerminalCommandType.DeleteUser, Olim);
        var mode = Cmd(TerminalCommandType.SetMode, null, Convert.ToBase64String(Encoding.UTF8.GetBytes("true")));
        var unknown = Cmd(TerminalCommandType.CaptureFace, Guid.NewGuid());
        _server.Pending.AddRange([upload, delete, mode, unknown]);

        _clock.Now += TimeSpan.FromSeconds(5);
        var tick = await bridge.TickAsync();
        tick.CommandsRun.Should().Be(4);
        _server.Results[upload.Id].Error.Should().BeNull();
        _server.Results[delete.Id].Error.Should().BeNull();
        _terminal.Users.Should().NotContainKey("1", "o'chirildi");
        _server.Results[mode.Id].Error.Should().BeNull();
        _terminal.AttendanceMode.Should().Be("manual");
        _store.Config.ActiveTerminal!.Mode.Should().Be(TerminalMode.Button, "rejim agent.json ga yozildi");
        tick.StatusReported.Should().BeTrue("rejim o'zgardi — holat darhol");
        _server.Statuses[^1].RequireConfirm.Should().BeTrue();
        _server.Results[unknown.Id].Error.Should().Contain("keshida yo'q");
        (await _store.GetCommandLogAsync(10)).Should().HaveCount(4);

        // Yuz olish: terminal kamerasi → JPEG serverga (natija) va terminalga (yuz).
        var capture = Cmd(TerminalCommandType.CaptureFace, Olim);
        _server.Pending.Add(capture);
        _terminal.CaptureJpeg = [0xFF, 0xD8, 9, 9];
        _clock.Now += TimeSpan.FromSeconds(5);
        (await bridge.TickAsync()).CommandsRun.Should().Be(1);
        _server.Results[capture.Id].Error.Should().BeNull();
        _server.Results[capture.Id].Result.Should().Be(Convert.ToBase64String(_terminal.CaptureJpeg), "olingan JPEG serverga");
        _terminal.Faces["1"].Should().Equal(_terminal.CaptureJpeg, "olingan yuz terminalga ham yozildi");

        // PushAll: faol xodimlar qayta yoziladi, serverdagi yuzlar ham.
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(jpeg), _clock.Now);
        _terminal.Faces.Clear();
        var pushAll = Cmd(TerminalCommandType.PushAll, null);
        _server.Pending.Add(pushAll);
        _clock.Now += TimeSpan.FromSeconds(5);
        (await bridge.TickAsync()).CommandsRun.Should().Be(1);
        _server.Results[pushAll.Id].Error.Should().BeNull();
        _server.Results[pushAll.Id].Result.Should().Be("1/1", "faol 1 xodim, 1 yuz");
        _terminal.Users.Should().ContainKey("1").And.NotContainKey("2");
        _terminal.Faces["1"].Should().Equal(jpeg);

        // WipeUsers: terminal tozalanadi, keyingi tick faol xodimlarni serverdagi yuzlari bilan qayta yozadi.
        var wipe = Cmd(TerminalCommandType.WipeUsers, null);
        _server.Pending.Add(wipe);
        _clock.Now += TimeSpan.FromSeconds(5);
        tick = await bridge.TickAsync();
        _server.Results[wipe.Id].Error.Should().BeNull();
        tick.EmployeesWritten.Should().Be(1, "shu tick'da qayta yoziladi");
        _terminal.Users.Should().ContainKey("1");
        _terminal.Faces["1"].Should().Equal(jpeg);

        // Belgilar tozalansa (yangi qurilma — yuzsiz): birinchi yozuvda serverdagi yangi yuz versiyasi ketadi.
        // (Terminalda yuz bor bo'lsa — 0.3.5 F6: ustiga yozilmaydi, First_write_keeps_a_face_already_on_the_terminal.)
        var newer = new byte[] { 0xFF, 0xD8, 7 };
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(newer), _clock.Now.AddMinutes(1));
        _terminal.Faces.Clear();
        await _store.ResetTerminalMarksAsync(FakeTerminal.Serial);
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1);
        _terminal.Faces["1"].Should().Equal(newer);
    }

    [Fact]
    public async Task Commands_fail_fast_when_terminal_is_offline_or_targeted_to_another_agent()
    {
        using var bridge = Bridge();
        await bridge.TickAsync();
        _store.State.AgentId.Should().Be(_server.AgentId, "holat hisobotidan");

        _terminal.Online = false;
        var cmd = Cmd(TerminalCommandType.UploadFace, Olim, "AA==");
        var other = Cmd(TerminalCommandType.DeleteUser, Olim) with { TargetAgentId = Guid.NewGuid() };
        _server.Pending.AddRange([cmd, other]);
        _clock.Now += TimeSpan.FromSeconds(5);
        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeFalse();
        _server.Results[cmd.Id].Error.Should().StartWith("Terminal ulanmagan");
        _server.Results.Should().NotContainKey(other.Id, "boshqa agentning buyrug'i");
        bridge.Status.Health.Should().Be(AgentHealth.Error);
        _server.TerminalStatuses[FakeTerminal.Serial].Online.Should().BeFalse("v2 holat ham oflayn");
    }

    // ---------- Holat hisoboti: v2 (hammasi) + v1 (birinchisi) ----------

    [Fact]
    public async Task Status_is_reported_on_change_and_every_interval()
    {
        _terminal.ClockOffset = TimeSpan.FromMinutes(5); // terminal soati 5 daqiqa oldinda
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _terminal.Users["5"] = ("Qadimgi", true);
        _terminal.FacedUsers.Add("5");
        var tick = await bridge.TickAsync();
        tick.StatusReported.Should().BeTrue();
        var st = _server.Statuses.Single();
        st.Online.Should().BeTrue();
        st.Serial.Should().Be(FakeTerminal.Serial);
        st.Model.Should().Be("DS-TEST");
        st.FacedTabels.Should().Equal(5);
        st.UserCount.Should().Be(2, "terminalda 5 + yozilgan faol 1");
        st.AgentName.Should().NotBeNullOrEmpty();
        st.RequireConfirm.Should().BeFalse("terminal avto rejimda (disable)");
        _store.State.LastStatusReportAt.Should().Be(_clock.GetUtcNow());
        // v2: ro'yxat + holat (DeviceId agentdan, soat farqi)
        _server.Terminals[FakeTerminal.Serial].Should().BeEquivalentTo(new Oylik.Contracts.V2.TerminalConfigDto(FakeTerminal.Serial, "Terminal 1", Oylik.Contracts.V2.TerminalMode.Auto, true, "DS-TEST", "V1", "192.0.2.10"));
        var v2 = _server.TerminalStatuses[FakeTerminal.Serial];
        v2.Online.Should().BeTrue();
        v2.DeviceId.Should().Be(AgentAttendance.DeviceId(FakeTerminal.Serial));
        v2.UsersCount.Should().Be(2);
        v2.FacesCount.Should().Be(1);
        v2.ClockDriftSec.Should().Be(300);
        log.Should().ContainSingle(l => l.Contains("soati farqi") && l.Contains("+300 s"));
        bridge.Status.Terminals.Should().ContainSingle().Which.ClockDriftSec.Should().Be(300);

        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).StatusReported.Should().BeFalse("oraliq o'tmadi, o'zgarish yo'q");
        _server.TerminalPuts.Should().Be(1, "ro'yxat terminal ulangach (model/proshivka bilan) bir marta yuboriladi, keyin o'zgarmasa — yo'q");
        log.Should().ContainSingle(l => l.Contains("soati farqi"), "har tick'da takrorlanmaydi");

        _terminal.Online = false;
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).StatusReported.Should().BeTrue("holat o'zgardi — darhol");
        _server.Statuses[^1].Online.Should().BeFalse();
        _server.Statuses[^1].Error.Should().NotBeNullOrEmpty();
        _server.Statuses[^1].RequireConfirm.Should().BeNull("oflayn — rejim noma'lum");
        _server.TerminalStatuses[FakeTerminal.Serial].Online.Should().BeFalse();
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().NotBeNullOrEmpty();

        _clock.Now += bridge.Options.StatusInterval;
        (await bridge.TickAsync()).StatusReported.Should().BeTrue("oraliq o'tdi");
        _server.Statuses.Should().HaveCount(3);
        _server.TerminalPuts.Should().Be(1);
    }

    // ---------- Import: terminal → server ----------

    [Fact]
    public async Task Unknown_terminal_users_are_created_on_server_and_their_taps_are_accepted()
    {
        using var bridge = Bridge();
        _terminal.Users["7"] = ("Нодир", true);
        _terminal.Users["A1"] = ("Noto'g'ri", true);
        var tick = await bridge.TickAsync();
        tick.Import.Should().Be(new AgentImportSummary(1, 1, 1), "7 — yangi, 1 — shu tick'da yozilgan (bor), A1 — o'tkazildi");
        var created = _server.Employees.Single(e => e.TabelNo == "7");
        created.FullName.Should().Be("Нодир");
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[created.Id].WrittenSignature.Should().NotBeNull("terminalda bor — qayta yozilmaydi");

        _terminal.Events.Add((1, "7", _clock.Now.AddMinutes(-5), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(1);
        _server.Taps.Single().EmployeeNo.Should().Be("7");

        _clock.Now += bridge.Options.StatusInterval;
        (await bridge.TickAsync()).Import.Should().Be(new AgentImportSummary(0, 2, 1));
    }

    // ---------- Tiklash: dastlabki import (kursor 0) ----------

    [Fact]
    public async Task New_agent_imports_terminal_history_after_creating_unknown_users()
    {
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Users["7"] = ("Нодир", true); // terminalda bor, serverda yo'q — voqeasi ham bor
        _terminal.Events.Add((1, "1", At(8).AddDays(-3), null));
        _terminal.Events.Add((2, "1", At(17).AddDays(-3), null));
        _terminal.Events.Add((3, "7", At(9).AddDays(-2), null));
        _terminal.Events.Add((4, "1", At(8).AddDays(-1), null));
        _terminal.Events.Add((5, "1", At(8), null));

        var tick = await bridge.TickAsync();
        tick.Import!.Added.Should().Be(1, "avval 3d — xodim importi");
        tick.EventsAdded.Should().Be(5, "30 kunlik tarix, noma'lum tabel voqeasi ham (import o'tgan)");
        tick.EventsSent.Should().Be(5);
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(new DateTimeOffset(2026, 9, 9, 0, 0, 0, TimeSpan.FromHours(5)), "30 kun oldingi yarim tundan");
        (await Cursor()).Should().Be(5);
        log.Should().Contain("Terminaldan dastlabki import (Terminal 1): 5 tanish (30 kun)");
        _server.Taps.Select(t => t.EmployeeNo).Should().Equal("1", "1", "7", "1", "1");
        (await _store.GetUnsentTapsAsync(10)).Should().BeEmpty();

        // Ikkinchi poll — oddiy oynada (2 kun), takror yo'q.
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(0);
        tick.EventsSent.Should().Be(0);
        _terminal.EventQueriesFrom[^1].Should().Be(_clock.Now - bridge.Options.EventsLookBack);
        _server.Taps.Should().HaveCount(5);
    }

    [Fact]
    public async Task Initial_import_waits_for_the_server_and_treats_duplicates_as_delivered()
    {
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8).AddDays(-2), null));
        _terminal.Events.Add((2, "1", At(9), null));
        _server.SeenTaps.Add((FakeTerminal.Serial, 1, At(8).AddDays(-2).UtcTicks)); // serverda 1-tanish allaqachon bor (eski agent yetkazgan)

        _server.Down = true;
        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue();
        tick.EventsAdded.Should().Be(0, "server yo'q — xodim importi o'tmagan, tarix keyinga");
        _terminal.EventQueriesFrom.Should().BeEmpty();
        (await Cursor()).Should().Be(0);
        log.Should().ContainSingle(l => l.Contains("dastlabki import keyinga"));
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        log.Should().ContainSingle(l => l.Contains("dastlabki import keyinga"), "har tick'da takrorlanmaydi");

        _server.Down = false;
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(2);
        tick.EventsSent.Should().Be(2, "serverdagi Duplicate ham yetkazilgan deb belgilanadi");
        (await _store.GetUnsentTapsAsync(10)).Should().BeEmpty();
        _server.Taps.Should().ContainSingle().Which.SerialNo.Should().Be(2, "takror yozilmadi");
        (await Cursor()).Should().Be(2);
        log.Should().Contain("Terminaldan dastlabki import (Terminal 1): 2 tanish (30 kun)");

        // Terminalda voqea yo'q holatda ham dastlabki import bir marta: kursor 0 qolsa ham keyingi poll oddiy oynada.
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        _terminal.EventQueriesFrom[^1].Should().Be(_clock.Now - bridge.Options.EventsLookBack);
    }

    // ---------- 0.3.5 F6: birinchi yozuvda terminaldagi yuz saqlanadi ----------

    /// <summary>
    /// F6: shu terminalga birinchi yozuv (belgi yo'q), lekin dastlabki import EMAS (kursor bor — masalan boshqa o'rnatmaga qayta ulangach):
    /// terminalda yuz bo'lsa — ustiga yozilmaydi (UploadFace avval o'chiradi; rad etilsa odam yuzsiz qolardi), faqat serverdagi versiya bilan
    /// belgilanadi; yuz yo'q bo'lsa — yuklanadi. Agent bu yuz versiyasini boshqa terminalga yozgan bo'lsa ham (kesh biladi) — o'sha qoida.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task First_write_keeps_a_face_already_on_the_terminal(bool terminalHasFace, bool agentKnowsTheFace)
    {
        var serverJpeg = new byte[] { 0xFF, 0xD8, 9, 9 };
        var terminalJpeg = new byte[] { 0xFF, 0xD8, 1, 1 };
        var version = _clock.Now.AddDays(-1);
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(serverJpeg), version);
        _terminal.Users["1"] = ("Олим ака", true);
        if (terminalHasFace)
            _terminal.Faces["1"] = terminalJpeg;
        await _store.SetCursorAsync(TerminalConfig.KeyOf("", TerminalUrl), 5); // tarix allaqachon o'qilgan — dastlabki import emas
        if (agentKnowsTheFace)
        {
            await _store.UpsertEmployeesAsync(_server.Employees);
            await _store.MarkFaceWrittenAsync(Olim, version); // boshqa terminalga yozilgan
        }

        using var bridge = Bridge();
        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        (await Cursor()).Should().Be(5);
        _terminal.Users["1"].Name.Should().Be("Олим ака");
        if (terminalHasFace)
        {
            _terminal.FaceUploads.Should().Be(0, "terminaldagi yuz ustiga yozilmaydi");
            _terminal.Faces["1"].Should().Equal(terminalJpeg);
        }
        else
        {
            _terminal.FaceUploads.Should().Be(1);
            _terminal.Faces["1"].Should().Equal(serverJpeg);
        }
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[Olim].FaceWrittenAt.Should().Be(version, "belgilandi — keyingi tick qayta urinmaydi");

        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        _terminal.FaceUploads.Should().Be(terminalHasFace ? 0 : 1);
    }

    // ---------- 0.3.5 G6-lite: terminaldagi mavjud foydalanuvchini jim buzmaslik ----------

    private const string ForeignName = "Boshqa Odam";

    /// <summary>
    /// G6-lite (b): terminalda shu tabelda BOSHQA odam (ismi serverdagiga mos emas, yozuv bizniki emas — belgi yo'q) va yuzi bor —
    /// yozilmaydi, yuzi ham; terminal holatida (LastError) va logda ismsiz ochiq yozuv. Holat oralig'igacha ro'yxat qayta so'ralmaydi.
    /// </summary>
    [Fact]
    public async Task Another_person_with_a_face_on_the_terminal_is_not_overwritten()
    {
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String([0xFF, 0xD8, 5, 5]), _clock.Now.AddDays(-1));
        _terminal.Users["1"] = (ForeignName, true);
        _terminal.FacedUsers.Add("1");
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        tick.EmployeesWritten.Should().Be(0);
        _terminal.Users["1"].Name.Should().Be(ForeignName, "jim buzilmadi");
        _terminal.FaceUploads.Should().Be(0);
        var notice = "tabel 1: terminaldagi ism boshqa — tegilmadi";
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().Be(notice);
        log.Should().ContainSingle(l => l.Contains(notice)).Which.Should().NotContain(ForeignName).And.NotContain("Олим");

        var lists = _terminal.UserLists;
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        _terminal.UserLists.Should().Be(lists, "ma'lum to'qnashuv — har 10 s ro'yxat so'ralmaydi");
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().Be(notice, "hal qilinmaguncha ko'rinadi");
        log.Should().ContainSingle(l => l.Contains(notice), "takror log yo'q");

        // PushAll — admin ongli buyrug'i (tasdiq): yoziladi, belgi yangilanadi, yozuv yo'qoladi.
        _server.Pending.Add(Cmd(TerminalCommandType.PushAll, null));
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).CommandsRun.Should().Be(1);
        _terminal.Users["1"].Name.Should().Be("Олим ака");
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[Olim].TerminalName.Should().Be("Олим ака");
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
    }

    /// <summary>
    /// G6-lite: to'qnashuv EMAS — (1) terminaldagi ism serverdagi bilan bir odam (kirill/lotin — NameMatch): yoziladi, yuzi joyida;
    /// (2) terminal foydalanuvchisi yuzsiz: hozirgidek qayta yoziladi.
    /// </summary>
    [Theory]
    [InlineData("Olim aka", true)]
    [InlineData(ForeignName, false)]
    public async Task Same_person_or_a_faceless_user_on_the_terminal_is_written(string terminalName, bool hasFace)
    {
        _terminal.Users["1"] = (terminalName, true);
        if (hasFace)
            _terminal.FacedUsers.Add("1");
        using var bridge = Bridge();
        var tick = await bridge.TickAsync();
        tick.EmployeesWritten.Should().Be(1);
        _terminal.Users["1"].Name.Should().Be("Олим ака");
        _terminal.FaceUploads.Should().Be(0);
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[Olim].TerminalName.Should().Be("Олим ака", "terminal qaytargan ism belgida");
    }

    /// <summary>
    /// G6-lite (a, c): desktopda qayta nomlash terminalga yetadi, yuz joyida (yuklash/o'chirish yo'q) — terminal ismni o'zgartirib saqlasa
    /// ham (ʻ → ?): belgida terminal QAYTARGAN ism, keyingi tekshiruvda u bilan solishtiriladi — soxta «boshqa ism» yo'q.
    /// </summary>
    [Fact]
    public async Task Rename_reaches_the_terminal_even_when_it_stores_the_name_differently()
    {
        _server.Employees[0] = _server.Employees[0] with { FullName = "Gʻulom Karimov" };
        _terminal.NameTransform = n => n.Replace('ʻ', '?');
        using var bridge = Bridge();
        await bridge.TickAsync();
        _terminal.Users["1"].Name.Should().Be("G?ulom Karimov");
        _terminal.FacedUsers.Add("1"); // yuz terminalda qo'lda olindi
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[Olim].TerminalName.Should().Be("G?ulom Karimov");

        _server.Employees[0] = _server.Employees[0] with { FullName = "Gʻulom Karimov Aka", UpdatedAt = _clock.Now };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        var tick = await bridge.TickAsync();
        tick.EmployeesWritten.Should().Be(1, "o'zimiz yozgan yozuv — qayta nomlash erkin");
        _terminal.Users["1"].Name.Should().Be("G?ulom Karimov Aka");
        _terminal.FacedUsers.Should().Contain("1", "yuz joyida");
        _terminal.FaceUploads.Should().Be(0);
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
    }

    /// <summary>
    /// G6-lite: biz yozgan xodim nofaol qilindi, lekin terminalda shu tabelga endi BOSHQA odam yuzi bilan yozilgan — o'chirilmaydi
    /// (server ismi — agent keshidagi oxirgi ism). O'zimiz yozgan (ism o'sha) — o'chadi.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deactivated_employee_is_deleted_only_if_the_terminal_still_has_our_person(bool replacedOnTerminal)
    {
        using var bridge = Bridge();
        await bridge.TickAsync();
        _terminal.Users["1"].Name.Should().Be("Олим ака");
        if (replacedOnTerminal)
            _terminal.Users["1"] = (ForeignName, true);
        _terminal.FacedUsers.Add("1");

        _server.Employees[0] = _server.Employees[0] with { IsActive = false, UpdatedAt = _clock.Now };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        await bridge.TickAsync();
        if (replacedOnTerminal)
        {
            _terminal.Users["1"].Name.Should().Be(ForeignName, "boshqa odam o'chirilmadi");
            _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().Be("tabel 1: terminaldagi ism boshqa — tegilmadi");
        }
        else
        {
            _terminal.Users.Should().NotContainKey("1", "o'zimizniki — o'chdi");
            _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
        }
    }

    /// <summary>
    /// G6-lite: biz yozgan tabelga terminalda keyin BOSHQA odam yuzi bilan yozildi, serverda xodimimiz yuzi yo'q — yuz importi (3d) uning
    /// yuzini xodimimizga KO'CHIRMAYDI (aks holda boshqa odam yuzi serverga, u yerdan boshqa terminallarga ketadi), ochiq ogohlantirish.
    /// </summary>
    [Fact]
    public async Task Another_persons_face_is_not_copied_to_our_employee()
    {
        using var bridge = Bridge();
        await bridge.TickAsync();
        _terminal.Users["1"] = (ForeignName, true);
        _terminal.Faces["1"] = [0xFF, 0xD8, 0xFF, 9];

        _clock.Now += bridge.Options.StatusInterval;
        await bridge.TickAsync();
        _server.Faces.Should().NotContainKey(Olim, "boshqa odam yuzi xodimimizga ko'chmadi");
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[Olim].FaceWrittenAt.Should().BeNull("«terminalda bor» deb belgilanmadi");
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().Be("tabel 1: terminaldagi ism boshqa — tegilmadi");
        _terminal.Users["1"].Name.Should().Be(ForeignName);

        _clock.Now += TimeSpan.FromSeconds(10); // 3d oralig'i ichida ham ogohlantirish turadi
        await bridge.TickAsync();
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().Be("tabel 1: terminaldagi ism boshqa — tegilmadi");
    }

    /// <summary>G6-lite: 0.3.4 belgisi (terminal ismi yo'q) — imzodagi biz yozgan ism (yoki uning kesilgan boshi) bizniki: qayta nomlash o'tadi.</summary>
    [Fact]
    public async Task Rename_after_upgrade_uses_the_name_in_the_old_mark()
    {
        _terminal.NameTransform = n => n.Length > 6 ? n[..6] : n; // terminal kesadi
        using var bridge = Bridge();
        await bridge.TickAsync();
        _terminal.Users["1"].Name.Should().Be("Олим а");
        await _store.MarkTerminalNameAsync(FakeTerminal.Serial, Olim, null); // 0.3.4 bazasi: faqat imzo
        _terminal.FacedUsers.Add("1");

        _server.Employees[0] = _server.Employees[0] with { FullName = "Олимжон", UpdatedAt = _clock.Now };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1);
        _terminal.Users["1"].Name.Should().Be("Олимжо");
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
    }

    /// <summary>
    /// 0.3.5 (Fable ko'rigi 3): import (belgida terminal ismi) → oynadan yuz olish foydalanuvchini qayta yozadi, terminal ismni o'zicha
    /// saqlaydi (bu yerda — katta harf) → belgidagi terminal ismi eskiradi. Desktopdagi keyingi qayta nomlash baribir terminalga yetadi:
    /// imzodagi biz yozgan ism ham bizniki; yuz buyrug'idan keyin eskirgan terminal ismi belgida qolmaydi.
    /// </summary>
    [Fact]
    public async Task Rename_reaches_the_terminal_after_import_and_a_face_capture()
    {
        using var bridge = Bridge();
        _clock.Now = At(10);
        _terminal.Users["7"] = ("Нодир Каримов", true);
        (await bridge.TickAsync()).Import!.Added.Should().Be(1);
        var nodir = _server.Employees.Single(e => e.TabelNo == "7").Id;
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[nodir].TerminalName.Should().Be("Нодир Каримов", "importda terminal ismi");

        _terminal.NameTransform = n => n.ToUpperInvariant();
        _terminal.CaptureJpeg = [0xFF, 0xD8, 7];
        await new AgentSettingsModel(_store, _clock).EnqueueCommandAsync(TerminalCommandType.CaptureFace, nodir);
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).CommandsRun.Should().Be(1);
        _terminal.Users["7"].Name.Should().Be("НОДИР КАРИМОВ", "yuz olish ismni qayta yozdi");
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[nodir].TerminalName.Should().BeNull("eskirgan terminal ismi tozalandi");

        var i = _server.Employees.FindIndex(e => e.Id == nodir);
        _server.Employees[i] = _server.Employees[i] with { FullName = "Бахтиёр Каримов", UpdatedAt = _clock.Now };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1, "o'zimiz yozgan yozuv — qayta nomlash erkin");
        _terminal.Users["7"].Name.Should().Be("БАХТИЁР КАРИМОВ");
        _terminal.Faces.Should().ContainKey("7", "yuz joyida");
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
    }

    /// <summary>
    /// 0.3.5 (Fable ko'rigi 3): yuzli xodim import qilingan, desktopda qayta nomlandi, lekin yozuvdan keyin terminal ismini qayta o'qib
    /// bo'lmadi — belgida importdagi (eskirgan) ism qoldi. Keyingi qayta nomlash baribir terminalga yetadi: imzodagi biz oxirgi yozgan ism
    /// ham bizniki («terminalda boshqa odam» deb to'xtamaydi).
    /// </summary>
    [Fact]
    public async Task Second_rename_reaches_the_terminal_when_the_name_read_back_failed()
    {
        using var bridge = Bridge();
        _clock.Now = At(10);
        _terminal.Users["7"] = ("Нодир Каримов", true);
        _terminal.Faces["7"] = [0xFF, 0xD8, 0xFF, 7];
        (await bridge.TickAsync()).Import!.Added.Should().Be(1);
        var nodir = _server.Employees.Single(e => e.TabelNo == "7").Id;
        var i = _server.Employees.FindIndex(e => e.Id == nodir);

        _server.Employees[i] = _server.Employees[i] with { FullName = "Бахтиёр Каримов", UpdatedAt = _clock.Now };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        _terminal.FailUserListAt = _terminal.UserLists + 2; // yozuvdan oldingi ro'yxat o'tadi, yozuvdan keyingisi — xato
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1);
        _terminal.Users["7"].Name.Should().Be("Бахтиёр Каримов");
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[nodir].TerminalName.Should().Be("Нодир Каримов", "qayta o'qib bo'lmadi — eskirgan");

        _server.Employees[i] = _server.Employees[i] with { FullName = "Бахтиёр Акбаров", UpdatedAt = _clock.Now };
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1, "o'zimiz yozgan yozuv — qayta nomlash erkin");
        _terminal.Users["7"].Name.Should().Be("Бахтиёр Акбаров");
        _terminal.Faces.Should().ContainKey("7", "yuz joyida");
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
    }

    // ---------- 0.3.5 W: uzoq to'xtash — oradagi tanishlar jim yo'qolmaydi ----------

    /// <summary>
    /// W: agent 5 kun to'xtagan (yoki ishlab turib terminalga 5 kun yetolmagan — terminal tanishlarni baribir yozadi): keyingi poll
    /// oxirgi muvaffaqiyatli polldan beri (+1 soat) o'qiydi — hamma oradagi tanish yetadi; serverda allaqachon bori — takror (yetkazilgan).
    /// Keyin oddiy 10 s poll yana 2 kunlik oynada (ortiqcha og'ir so'rov yo'q).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Five_days_without_polling_reads_the_whole_gap(bool agentRestarted)
    {
        _terminal.FilterByTime = true;
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8), null));
        var bridge = Bridge();
        try
        {
            (await bridge.TickAsync()).EventsAdded.Should().Be(1, "dastlabki import");
            _clock.Now += TimeSpan.FromSeconds(10);
            await bridge.TickAsync();
            _terminal.EventQueriesFrom[^1].Should().Be(_clock.Now - bridge.Options.EventsLookBack, "oddiy poll — 2 kun");
            var lastPoll = _clock.Now;

            for (var d = 1; d <= 5; d++)
                _terminal.Events.Add((1 + d, "1", At(8).AddDays(d), null)); // to'xtagan paytdagi tanishlar (har kuni bittadan)
            _server.SeenTaps.Add((FakeTerminal.Serial, 2, At(8).AddDays(1).UtcTicks)); // 2-tanish serverda allaqachon bor
            if (agentRestarted)
            {
                bridge.Dispose();
                _clock.Now = At(18).AddDays(5).AddMinutes(30);
                bridge = Bridge();
            }
            else
            {
                _terminal.Online = false; // agent ishlayapti, terminal tarmoqda yo'q
                _clock.Now = At(18).AddDays(1);
                (await bridge.TickAsync()).TerminalConnected.Should().BeFalse();
                _terminal.Online = true;
                _clock.Now = At(18).AddDays(5).AddMinutes(30);
            }
            var tick = await bridge.TickAsync();
            // Qayta ishga tushgach — bazadagi vaqt (10 daqiqada bir yoziladi: 18:00 dagi poll); ishlab turganda — xotiradagi oxirgi poll.
            var since = agentRestarted ? At(18) : lastPoll;
            _terminal.EventQueriesFrom[^1].Should().Be(since - TimeSpan.FromHours(1), "oxirgi muvaffaqiyatli polldan beri, +1 soat");
            tick.EventsAdded.Should().Be(5, "5 kunlik hamma tanish");
            tick.EventsSent.Should().Be(5, "serverda bori ham yetkazilgan hisoblanadi");
            _server.Taps.Select(t => t.SerialNo).Should().Equal(1L, 3L, 4L, 5L, 6L);
            (await Cursor()).Should().Be(6);

            _clock.Now += TimeSpan.FromSeconds(10);
            await bridge.TickAsync();
            _terminal.EventQueriesFrom[^1].Should().Be(_clock.Now - bridge.Options.EventsLookBack, "keyingi poll — yana 2 kun");
        }
        finally
        {
            bridge.Dispose();
        }
    }

    /// <summary>W: 40 kun uzilish — terminal xotirasi chegarasi (35 kun) o'qiladi, qolgani yo'qolganini terminal holati (LastError) va log aytadi.</summary>
    [Fact]
    public async Task Gap_longer_than_35_days_reads_35_days_and_says_what_was_not_read()
    {
        _terminal.FilterByTime = true;
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8), null));
        using (var first = Bridge())
            (await first.TickAsync()).EventsAdded.Should().Be(1);

        _terminal.Events.Add((2, "1", At(8).AddDays(2), null)); // 35 kundan eski — terminal oynasidan tashqarida
        _terminal.Events.Add((3, "1", At(8).AddDays(39), null));
        _clock.Now = At(18).AddDays(40);
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        var tick = await bridge.TickAsync();
        _terminal.EventQueriesFrom[^1].Should().Be(_clock.Now - bridge.Options.EventsMaxLookBack);
        tick.EventsAdded.Should().Be(1, "35 kun ichidagi tanish");
        var from = TimeZoneInfo.ConvertTime(_clock.Now - bridge.Options.EventsMaxLookBack, TimeZoneInfo.Local).ToString("dd.MM.yyyy");
        var notice = $"40 kun uzilish — {from} dan oldingi tanishlar o'qilmadi";
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().Be(notice);
        _server.TerminalStatuses[FakeTerminal.Serial].Online.Should().BeTrue();
        log.Should().Contain(l => l.Contains(notice));

        // Yozuv bir hafta ko'rinadi, keyin holat toza.
        _clock.Now += bridge.Options.GapNoticeDuration;
        await bridge.TickAsync();
        _server.TerminalStatuses[FakeTerminal.Serial].LastError.Should().BeNull();
    }

    /// <summary>W: 0.3.4 bazasi (TerminalCursors'da PolledAt yo'q) ochiladi — ustun qo'shiladi, kursor joyida, versiya o'sha (eski agentga qaytish xavfsiz).</summary>
    [Fact]
    public async Task Agent_db_without_polled_at_opens_and_keeps_the_cursor()
    {
        await _store.SetCursorAsync(FakeTerminal.Serial, 42);
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(_root, "agent.db");
        await using (var raw = new SqliteConnection($"Data Source={path}"))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            cmd.CommandText = "ALTER TABLE TerminalCursors DROP COLUMN PolledAt;";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        _store = new AgentStore(path);
        await _store.OpenAsync();
        _store.State.SchemaVersion.Should().Be(5, "versiya oshmadi — 0.3.4 agent bazani qayta yaratmaydi");
        var row = await _store.GetCursorRowAsync(FakeTerminal.Serial);
        row!.LastSerialNo.Should().Be(42);
        row.PolledAt.Should().BeNull();
        await _store.MarkPolledAsync(FakeTerminal.Serial, _clock.Now);
        (await _store.GetCursorRowAsync(FakeTerminal.Serial))!.PolledAt.Should().Be(_clock.Now);
    }

    // ---------- Bosqich 8 §0.3: «Dastlabki import: N kun» (B4 G2: agent.json initialLookBackDays) ----------

    [Fact]
    public async Task Initial_look_back_is_read_from_agent_json_without_restart()
    {
        // B4 (G2): agent.json qo'lda tahrirlansa — kuzatuvchi Load() chaqiradi (hot reload), kursori yo'q terminal shu qiymat bilan.
        var text = await File.ReadAllTextAsync(_store.ConfigFile.Path);
        text.Should().Contain("\"initialLookBackDays\": 30", "standart qiymat faylda ko'rinadi");
        await File.WriteAllTextAsync(_store.ConfigFile.Path, text.Replace("\"initialLookBackDays\": 30", "\"initialLookBackDays\": 3"));
        _store.ConfigFile.Load().Ok.Should().BeTrue();
        _store.Config.InitialLookBackDays.Should().Be(3);
        using var bridge = Bridge();
        _clock.Now = At(18);

        await bridge.TickAsync();
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.FromHours(5)), "agent.json dagi 3 kun — yarim tundan");
    }

    [Fact]
    public async Task Initial_look_back_moves_from_agent_db_to_agent_json_once()
    {
        // B4 (G2): eski agent qiymatni agent.db (State) da saqlagan — ochilganda agent.json ga (0–30 ga qisilib), ustun standartga qaytadi.
        await _store.UpdateStateAsync(s => s.InitialLookBackDays = 90);
        var path = Path.Combine(_root, "agent.db");
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        var log = new List<string>();
        using (var again = new AgentStore(path, log.Add))
        {
            await again.OpenAsync();
            again.Config.InitialLookBackDays.Should().Be(30, "chegara 0–30");
            again.State.InitialLookBackDays.Should().Be(AgentConfig.DefaultInitialLookBackDays, "ko'chgach ustun standartga");
            again.Config.Terminals.Should().NotBeEmpty("terminallar ro'yxati o'zgarmadi");
            log.Should().ContainSingle(l => l.Contains("initialLookBackDays = 30") && l.Contains("bazada 90 edi"));
            await again.UpdateStateAsync(s => s.InitialLookBackDays = 7);
        }
        SqliteConnection.ClearAllPools();
        _store = new AgentStore(path);
        await _store.OpenAsync();
        _store.Config.InitialLookBackDays.Should().Be(7);
        _store.State.InitialLookBackDays.Should().Be(AgentConfig.DefaultInitialLookBackDays);
        _store.State.SchemaVersion.Should().Be(AgentState.CurrentSchemaVersion, "versiya oshmaydi — eski agent bazani qayta yaratmaydi");
    }

    [Theory]
    [InlineData("Олим ака", "Олим ака", true)]
    [InlineData("  олим   АКА ", "Олим ака", true)]
    [InlineData("Олим", "Олим Каримов", true)]
    [InlineData("Олим Каримов", "Олим", true)]
    [InlineData("Олим", "Олимжон Каримов", false)]
    [InlineData("Олим ака", "Олим Каримов", false)]
    [InlineData("Абдурахмонов Абдул", "Абдурахмонов Абдулла Ахмедович", true)]
    [InlineData("Санжар", "Олим", false)]
    [InlineData("", "Олим", false)]
    public void Join_check_name_match_ignores_case_spaces_and_terminal_truncation(string terminalName, string serverName, bool same)
    {
        // B4 (G3): butun so'zli bosh — mos; 15+ belgili bosh — terminal qirqqan deb mos; qolgani — mos kelmaydi.
        AgentSettingsModel.SameName(terminalName, serverName).Should().Be(same);
    }

    [Fact]
    public async Task Initial_import_depth_comes_from_the_setting()
    {
        await _store.SaveConfigAsync(c => c.WithInitialLookBackDays(7)); // B4 (G2): agent.json
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8).AddDays(-1), null));

        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(new DateTimeOffset(2026, 10, 2, 0, 0, 0, TimeSpan.FromHours(5)), "faqat 7 kun — yarim tundan");
        log.Should().Contain("Terminaldan dastlabki import (Terminal 1): 1 tanish (7 kun)");
    }

    /// <summary>
    /// 0.3.5 (Fable ko'rigi 2): dastlabki import oynasi N kun oldingi MAHALLIY yarim tundan — o'sha kunning ertalabki Keldi'si ham olinadi
    /// (oyna «hozir − N kun» soatidan boshlansa birinchi tanish kechki Ketdi bo'lib, server uni Keldi deb olardi — juftlar teskari).
    /// Zona — Windows'niki (bu yerda +05:00); UTC yarim tuni (05:00) emas.
    /// </summary>
    [Fact]
    public async Task Initial_import_starts_at_local_midnight_n_days_ago()
    {
        await _store.SaveConfigAsync(c => c.WithInitialLookBackDays(3));
        using var bridge = Bridge();
        _clock.Now = At(18);
        _terminal.FilterByTime = true;
        _terminal.Events.Add((1, "1", At(23, 59).AddDays(-4), null)); // oynadan oldin
        _terminal.Events.Add((2, "1", At(0, 1).AddDays(-3), null));   // 3 kun oldin, tun (UTC bo'yicha hali oldingi kun)
        _terminal.Events.Add((3, "1", At(8).AddDays(-3), null));      // 3 kun oldin, ertalab — «o'sha soat» (18:00) oynasida yo'q edi
        _terminal.Events.Add((4, "1", At(19).AddDays(-3), null));
        _terminal.Events.Add((5, "1", At(8), null));

        var tick = await bridge.TickAsync();
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.FromHours(5)));
        tick.EventsAdded.Should().Be(4, "yarim tundan keyingi hammasi, oldingisi yo'q");
        _server.Taps.Select(t => t.OccurredAt).Should().Equal(At(0, 1).AddDays(-3), At(8).AddDays(-3), At(19).AddDays(-3), At(8));
    }

    [Fact]
    public async Task Initial_import_zero_days_sets_cursor_to_current_serial_and_imports_nothing()
    {
        await _store.SaveConfigAsync(c => c.WithInitialLookBackDays(0));
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Users["7"] = ("Нодир", true); // xodim importi (3d) o'zgarmaydi — faqat voqealar tarixi olinmaydi
        _terminal.Events.Add((1, "1", At(8), null));
        _terminal.Events.Add((2, "7", At(9), null));
        _terminal.Events.Add((3, "1", At(17), null));

        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        tick.Import!.Added.Should().Be(1, "xodim importi avvalgidek");
        tick.EventsAdded.Should().Be(0, "N=0 — tarix olinmaydi");
        tick.EventsSent.Should().Be(0);
        (await Cursor()).Should().Be(3, "kursor terminalning joriy oxirgi SerialNo'siga qo'yildi");
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(_clock.Now - bridge.Options.EventsLookBack, "oddiy oyna — 30 kun so'ralmaydi");
        log.Should().Contain("Dastlabki import o'tkazib yuborildi (Terminal 1): kursor 3");
        log.Should().NotContain(l => l.StartsWith("Terminaldan dastlabki import"));
        _server.Taps.Should().BeEmpty();

        // Keyingi voqea — oddiy yo'lda yoziladi; eski 1–3 hech qachon olinmaydi.
        _terminal.Events.Add((4, "1", At(17, 30), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(1);
        _server.Taps.Should().ContainSingle().Which.OccurredAt.Should().Be(At(17, 30));
        (await Cursor()).Should().Be(4);
    }

    // ---------- Bosqich 8 §0.2: xodimsiz o'rnatma — import «Davom et» gacha kutadi ----------

    [Fact]
    public async Task Empty_installation_blocks_terminal_import_until_user_confirms()
    {
        _server.Employees.Clear(); // Kompyuter ID xato bo'lishi mumkin — o'rnatmada xodim yo'q
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Users["7"] = ("Нодир", true);
        _terminal.Faces["7"] = [0xFF, 0xD8, 7];
        _terminal.Events.Add((1, "7", At(8), null));

        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        tick.ServerError.Should().BeNull();
        tick.StatusReported.Should().BeTrue("holat hisoboti to'xtamaydi");
        tick.Import.Should().BeNull("terminaldan xodim importi kutadi");
        tick.FacesImported.Should().Be(0);
        tick.EventsAdded.Should().Be(0, "tanishlar ham kutadi — tasdiqlanmagan o'rnatmaga yuborilmasin");
        (await Cursor()).Should().Be(0);
        _terminal.EventQueriesFrom.Should().BeEmpty();
        _server.Employees.Should().BeEmpty("begona o'rnatmaga xodim yaratilmadi");
        log.Should().ContainSingle(l => l.StartsWith("Bu o'rnatmada xodim yo'q — Kompyuter ID to'g'rimi?"));
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        log.Should().ContainSingle(l => l.StartsWith("Bu o'rnatmada xodim yo'q"), "har tick'da takrorlanmaydi");

        // Sozlamalar oynasi: ogohlantirish ko'rinadi; «Davom et» → bayroq agent.db da, sikl davom etadi.
        var model = new AgentSettingsModel(_store, _clock, log: log.Add);
        (await model.LoadAsync()).NeedsImportConfirmation.Should().BeTrue();
        await model.ConfirmImportAsync();
        model.Current!.NeedsImportConfirmation.Should().BeFalse();
        _store.State.ImportConfirmed.Should().BeTrue();

        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.Import!.Added.Should().Be(1);
        tick.FacesImported.Should().Be(1);
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(1);
        (await Cursor()).Should().Be(1);
        _server.Employees.Should().ContainSingle().Which.TabelNo.Should().Be("7");
        log.Should().Contain("Terminaldan dastlabki import (Terminal 1): 1 tanish (30 kun)");
    }

    [Fact]
    public async Task Installation_with_employees_imports_without_confirmation()
    {
        using var bridge = Bridge();
        _clock.Now = At(18);
        _terminal.Users["7"] = ("Нодир", true);
        _terminal.Events.Add((1, "1", At(8), null));
        var tick = await bridge.TickAsync();
        tick.Import!.Added.Should().Be(1, "odatiy yo'l — tasdiqsiz");
        tick.EventsAdded.Should().Be(1);
        _store.State.ImportConfirmed.Should().BeFalse("bayroq kerak bo'lmadi");
        (await new AgentSettingsModel(_store, _clock).LoadAsync()).NeedsImportConfirmation.Should().BeFalse();
    }

    // ---------- Tiklash: terminal → server yuz importi ----------

    [Fact]
    public async Task Faces_present_on_terminal_but_missing_on_server_are_copied_once()
    {
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        byte[] olimJpeg = [0xFF, 0xD8, 1], nodirJpeg = [0xFF, 0xD8, 7];
        _terminal.Users["1"] = ("Олим ака", true);
        _terminal.Faces["1"] = olimJpeg; // terminalda yuz bor, serverda yo'q
        _terminal.Users["2"] = ("Санжар", false); // yuzsiz
        _terminal.Users["7"] = ("Нодир", true); // serverda yo'q xodim — avval import, keyin yuzi
        _terminal.Faces["7"] = nodirJpeg;

        var tick = await bridge.TickAsync();
        tick.Import!.Added.Should().Be(1);
        tick.FacesImported.Should().Be(2);
        var nodir = _server.Employees.Single(e => e.TabelNo == "7").Id;
        _server.FacePuts.Should().BeEquivalentTo([Olim, nodir]);
        Convert.FromBase64String(_server.Faces[Olim].JpegBase64).Should().Equal(olimJpeg);
        Convert.FromBase64String(_server.Faces[nodir].JpegBase64).Should().Equal(nodirJpeg);
        _server.FaceGets.Should().NotContain(Sanjar, "terminalda yuzi yo'q — so'ralmaydi");
        _terminal.Faces["1"].Should().Equal(olimJpeg, "terminaldagi yuz o'zgarmadi");
        log.Should().Contain("Terminaldan serverga 2 yuz ko'chirildi (Terminal 1)");
        var marks = await _store.GetTerminalMarksAsync(FakeTerminal.Serial);
        marks[Olim].FaceWrittenAt.Should().Be(_clock.Now, "server bergan UpdatedAt");
        (await _store.GetEmployeesAsync()).Single(e => e.Id == Olim).FaceWrittenAt.Should().Be(_clock.Now, "keshda ham — boshqa terminallar uchun");
        marks.Should().NotContainKey(Sanjar);

        // Keyingi holat oralig'i — har xodim bir marta: qayta so'ralmaydi, qayta yozilmaydi.
        _clock.Now += bridge.Options.StatusInterval;
        _server.FaceGets.Clear();
        tick = await bridge.TickAsync();
        tick.FacesImported.Should().Be(0);
        _server.FacePuts.Should().HaveCount(2);
        _server.FaceGets.Should().BeEmpty();
    }

    [Fact]
    public async Task Recovery_keeps_terminal_face_when_server_already_has_one()
    {
        using var bridge = Bridge();
        byte[] terminalJpeg = [0xFF, 0xD8, 1], serverJpeg = [0xFF, 0xD8, 2], newerJpeg = [0xFF, 0xD8, 3];
        _terminal.Users["1"] = ("Олим ака", true);
        _terminal.Faces["1"] = terminalJpeg;
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(serverJpeg), _clock.Now.AddDays(-1));

        // Yangi agent (kursor 0): birinchi yozuv terminaldagi yuzni ustiga yozmaydi, serverga ham PUT yo'q — faqat belgi.
        var tick = await bridge.TickAsync();
        tick.FacesImported.Should().Be(0);
        _server.FacePuts.Should().BeEmpty();
        _terminal.Faces["1"].Should().Equal(terminalJpeg, "terminalda allaqachon bor — qayta yuklanmadi");
        (await _store.GetTerminalMarksAsync(FakeTerminal.Serial))[Olim].FaceWrittenAt.Should().Be(_clock.Now.AddDays(-1));

        // Desktop serverdagi yuzni yangiladi (UploadFace buyrug'i) → odatdagidek terminalga ketadi.
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(newerJpeg), _clock.Now.AddMinutes(1));
        var upload = Cmd(TerminalCommandType.UploadFace, Olim, Convert.ToBase64String(newerJpeg));
        _server.Pending.Add(upload);
        _clock.Now += TimeSpan.FromMinutes(2);
        (await bridge.TickAsync()).CommandsRun.Should().Be(1);
        _server.Results[upload.Id].Error.Should().BeNull();
        _terminal.Faces["1"].Should().Equal(newerJpeg);
    }

    // ---------- Bosqich 8 §2–3: bir nechta terminal ----------

    private FakeTerminal AddTerminal(string url, string serial, string name, TerminalMode mode)
    {
        var fake = new FakeTerminal { SerialNo = serial, Now = () => _clock.Now };
        _terminals[HikTerminalClient.NormalizeUrl(url)] = fake;
        _store.Secrets.SetTerminalPassword(TerminalConfig.KeyOf("", url), "pass");
        _store.SaveConfigAsync(c => c.WithTerminal(new TerminalConfig { Name = name, Url = url, Mode = mode })).GetAwaiter().GetResult();
        return fake;
    }

    [Fact]
    public async Task All_enabled_terminals_work_in_parallel_with_own_cursors_marks_and_modes()
    {
        var log = new List<string>();
        var jpeg = new byte[] { 0xFF, 0xD8, 4, 2 };
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(jpeg), _clock.Now.AddDays(-1));
        var entrance = AddTerminal("192.0.2.11", "SERIAL-IN", "Kirish", TerminalMode.In);
        var exit = AddTerminal("192.0.2.12", "SERIAL-OUT", "Chiqish", TerminalMode.Out);
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8, 0), null));
        entrance.Events.Add((1, "1", At(8, 0, 30), null)); // boshqa terminalda 30 s keyin — takror qarori SERVERDA (agent yuboradi)
        exit.Events.Add((1, "1", At(17, 0), null));

        var tick = await bridge.TickAsync();
        tick.TerminalsTotal.Should().Be(3);
        tick.TerminalsConnected.Should().Be(3);
        tick.TerminalConnected.Should().BeTrue("hammasi ulangan");
        tick.EmployeesWritten.Should().Be(3, "faol xodim har terminalga");
        foreach (var t in new[] { _terminal, entrance, exit })
        {
            t.Users.Should().ContainKey("1").And.NotContainKey("2");
            t.Faces["1"].Should().Equal(jpeg, "yuz har terminalga");
        }
        tick.EventsAdded.Should().Be(3);
        tick.EventsSent.Should().Be(3, "ikki terminaldagi 30 s ichidagi tanishlar ham yuboriladi — takror qarori serverda");
        _server.Taps.Select(t => t.TerminalSerial).Should().BeEquivalentTo([FakeTerminal.Serial, "SERIAL-IN", "SERIAL-OUT"]);
        (await _store.GetCursorAsync("SERIAL-IN")).Should().Be(1);
        (await _store.GetCursorAsync("SERIAL-OUT")).Should().Be(1);
        _store.Config.Terminals.Select(t => t.Serial).Should().Equal(FakeTerminal.Serial, "SERIAL-IN", "SERIAL-OUT");
        _server.Terminals.Should().HaveCount(3);
        _server.Terminals["SERIAL-IN"].Mode.Should().Be(Oylik.Contracts.V2.TerminalMode.In);
        _server.Terminals["SERIAL-OUT"].Mode.Should().Be(Oylik.Contracts.V2.TerminalMode.Out);
        _server.TerminalStatuses.Should().HaveCount(3);
        _server.TerminalStatuses["SERIAL-IN"].DeviceId.Should().Be(AgentAttendance.DeviceId("SERIAL-IN"));
        bridge.Status.Terminals.Select(t => (t.Name, t.Online)).Should().Equal(("Terminal 1", true), ("Kirish", true), ("Chiqish", true));
        entrance.AttendanceMode.Should().Be("disable", "in rejimi — tugmasiz");

        // Bitta terminal o'chib qoldi — qolganlari ishlayveradi; holatda aynan u oflayn.
        exit.Online = false;
        _terminal.Events.Add((2, "1", At(18, 5), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.TerminalsConnected.Should().Be(2);
        tick.TerminalConnected.Should().BeFalse();
        tick.TerminalError.Should().Contain("Chiqish");
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(1);
        _server.TerminalStatuses["SERIAL-OUT"].Online.Should().BeFalse();
        _server.TerminalStatuses["SERIAL-IN"].Online.Should().BeTrue();
        bridge.Status.Health.Should().Be(AgentHealth.Error);

        // Yangi xodim → hamma onlayn terminalga; oflaynga u qaytgach.
        _server.Employees.Add(new EmployeeDto(Guid.NewGuid(), "Нодир", null, true, _clock.Now, null, "3"));
        _clock.Now += bridge.Options.EmployeesSafetyInterval;
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(2);
        exit.Users.Should().NotContainKey("3");
        exit.Online = true;
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1, "qaytgan terminalga yetib bormagan xodim");
        exit.Users.Should().ContainKey("3");
    }

    [Fact]
    public async Task New_terminal_added_to_agent_json_gets_everything_written_without_touching_others()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 4, 2 };
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(jpeg), _clock.Now.AddDays(-1));
        using var bridge = Bridge();
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(1);
        _clock.Now += TimeSpan.FromSeconds(10);

        var garage = AddTerminal("192.0.2.13", "SERIAL-G", "Garaj", TerminalMode.Button); // odam agent.json ga qo'shdi (Saved → StateChanged)
        var tick = await bridge.TickAsync();
        tick.EmployeesWritten.Should().Be(1, "faqat yangi terminalga");
        garage.Users["1"].Should().Be(("Олим ака", true));
        garage.Faces["1"].Should().Equal(jpeg);
        garage.AttendanceMode.Should().Be("manual", "button rejimi — tugmalar");
        _terminal.Users.Should().HaveCount(1, "eski terminalga tegilmadi");
        (await _store.GetTerminalMarksAsync("SERIAL-G"))[Olim].FaceWrittenAt.Should().NotBeNull();
        _server.Terminals.Should().HaveCount(2);

        // Terminal ro'yxatdan o'chirildi → PUT'da yo'q, holat yuborilmaydi.
        await _store.SaveConfigAsync(c => c.WithoutTerminal("SERIAL-G"));
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        _server.Terminals.Should().HaveCount(1);
        _server.TerminalStatuses.Should().NotContainKey("SERIAL-G");
    }

    [Fact]
    public async Task Terminal_history_reset_bumps_epoch_and_restarts_cursor()
    {
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8), null));
        _terminal.Events.Add((2, "1", At(9), null));
        _terminal.Events.Add((3, "1", At(10), null));
        (await bridge.TickAsync()).EventsAdded.Should().Be(3);
        (await Cursor()).Should().Be(3);

        // Terminal tarixi tozalandi (sbros): SerialNo 1 dan qaytadan, vaqt yangi.
        _terminal.Events.Clear();
        _terminal.Events.Add((1, "1", At(18, 30), null));
        _clock.Now = At(18, 40);
        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1, "yangi davr voqeasi");
        tick.EventsSent.Should().Be(1, "kalitda OccurredAt bor — eski 1 bilan to'qnashmaydi");
        var cursor = await _store.GetCursorRowAsync(FakeTerminal.Serial);
        cursor!.Epoch.Should().Be(1);
        cursor.LastSerialNo.Should().Be(1);
        log.Should().ContainSingle(l => l.Contains("Terminal tarixi tozalangan") && l.Contains("epoch 1"));
        _server.Taps.Should().HaveCount(4);

        // Voqea yo'q holatda (bo'sh ro'yxat) sbros deb hisoblanmaydi.
        _terminal.Events.Clear();
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        (await _store.GetCursorRowAsync(FakeTerminal.Serial))!.Epoch.Should().Be(1);
    }

    // ---------- §2.7: terminal soatini tuzatish (avtomatik — agent.json autoClockFix; oynadan — model) ----------

    [Fact]
    public async Task Clock_drift_is_fixed_automatically_once_a_day_when_enabled()
    {
        await _store.SaveConfigAsync(c => c.WithAutoClockFix(true));
        _terminal.ClockOffset = TimeSpan.FromMinutes(5);
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(9);

        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        _terminal.TimeSets.Should().Be(1, "farq 300 s > 2 daqiqa — soat qo'yildi");
        _terminal.ClockOffset.Should().Be(TimeSpan.Zero);
        bridge.Status.Terminals.Single().ClockDriftSec.Should().Be(0);
        log.Should().ContainSingle(l => l.Contains("soati tuzatildi") && l.Contains("+300 s → 0 s"));
        log.Should().NotContain(l => l.Contains("soati farqi"), "tuzatilgach ogohlantirish yo'q");
        _server.TerminalStatuses[FakeTerminal.Serial].ClockDriftSec.Should().Be(0);

        // O'sha kuni yana farq — ikkinchi marta tuzatilmaydi (kuniga bir marta), faqat ogohlantirish.
        _terminal.ClockOffset = TimeSpan.FromMinutes(-4);
        _clock.Now += TimeSpan.FromHours(2);
        await bridge.TickAsync();
        _terminal.TimeSets.Should().Be(1);
        log.Should().ContainSingle(l => l.Contains("soati farqi") && l.Contains("-240 s"));
        bridge.Status.Terminals.Single().ClockDriftSec.Should().Be(-240);

        // Ertasi kun — yana tuzatiladi.
        _clock.Now += TimeSpan.FromDays(1);
        await bridge.TickAsync();
        _terminal.TimeSets.Should().Be(2);
        _terminal.ClockOffset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task Clock_drift_is_only_reported_when_auto_fix_is_off()
    {
        _terminal.ClockOffset = TimeSpan.FromMinutes(5);
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        await bridge.TickAsync();
        _terminal.TimeSets.Should().Be(0, "autoClockFix standart — o'chiq");
        _terminal.ClockOffset.Should().Be(TimeSpan.FromMinutes(5));
        log.Should().ContainSingle(l => l.Contains("soati farqi") && l.Contains("+300 s"));
    }

    [Fact]
    public async Task Clock_can_be_fixed_from_the_window_and_failure_is_reported()
    {
        using var bridge = Bridge();
        await bridge.TickAsync(); // seriya aniqlanadi — kalit seriya
        _terminal.ClockOffset = TimeSpan.FromMinutes(5);
        var log = new List<string>();
        var model = new AgentSettingsModel(_store, _clock, terminalClientFactory: (url, pass) => new HikTerminalClient(url, "admin", pass, new HttpClient(_terminal)), log: log.Add);
        var saved = 0;
        model.Saved += () => saved++;

        var r = await model.FixClockAsync();
        r.Ok.Should().BeTrue(r.Error);
        r.DriftBefore.Should().Be(300);
        r.DriftAfter.Should().Be(0);
        _terminal.TimeSets.Should().Be(1);
        saved.Should().Be(1, "sikl darhol qayta o'lchaydi");
        log.Should().ContainSingle(l => l.Contains("soati tuzatildi") && l.Contains("oynadan"));

        (await model.FixClockAsync("url:http://192.0.2.99")).Outcome.Should().Be(AgentTerminalOutcome.UrlRequired, "ro'yxatda yo'q terminal");
        _terminal.Online = false;
        var failed = await model.FixClockAsync();
        failed.Outcome.Should().Be(AgentTerminalOutcome.Failed);
        failed.Error.Should().NotBeNullOrEmpty();
        log.Should().ContainSingle(l => l.Contains("tuzatib bo'lmadi"));
    }

    // ---------- Bosqich 8 §6: oynadan lokal buyruqlar (baza navbati) ----------

    [Fact]
    public async Task Local_commands_from_the_window_run_on_the_terminal_without_server_results()
    {
        using var bridge = Bridge();
        _clock.Now = At(10);
        await bridge.TickAsync(); // xodimlar terminalga
        _terminal.CaptureJpeg = [0xFF, 0xD8, 9, 9];
        var model = new AgentSettingsModel(_store, _clock);
        var capture = await model.EnqueueCommandAsync(TerminalCommandType.CaptureFace, Olim);
        var push = await model.EnqueueCommandAsync(TerminalCommandType.PushAll);
        (await model.GetCommandAsync(capture))!.FinishedAt.Should().BeNull("hali navbatda");

        _clock.Now += TimeSpan.FromSeconds(10);
        var tick = await bridge.TickAsync();
        tick.CommandsRun.Should().Be(2);
        var done = (await model.GetCommandAsync(capture))!;
        done.Done.Should().BeTrue(done.Error);
        done.Local.Should().BeTrue();
        Convert.FromBase64String(done.ResultBase64!).Should().Equal(_terminal.CaptureJpeg, "olingan yuz natijada — oyna ko'rsatadi");
        _terminal.Faces["1"].Should().Equal(_terminal.CaptureJpeg, "terminalga yozildi");
        _server.FacePuts.Should().Contain(Olim, "oynadan olingan yuz serverga ham");
        (await model.GetCommandAsync(push))!.Done.Should().BeTrue();
        _server.Results.Should().BeEmpty("lokal buyruq natijasi serverga yuborilmaydi");
        (await model.RecentCommandsAsync()).Should().HaveCount(2);

        // Terminal o'chib qolsa — lokal buyruq xato bilan tugaydi (bazada), server so'ralmaydi.
        _terminal.Online = false;
        var wipe = await model.EnqueueCommandAsync(TerminalCommandType.WipeUsers);
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        var failed = (await model.GetCommandAsync(wipe))!;
        failed.FinishedAt.Should().NotBeNull();
        failed.Done.Should().BeFalse();
        failed.Error.Should().Contain("Terminal ulanmagan");
        _server.Results.Should().BeEmpty();
    }

    // ---------- agent.db ----------

    [Fact]
    public async Task Store_persists_state_config_and_secrets_and_survives_reopen()
    {
        await _store.SetCursorAsync(FakeTerminal.Serial, 42);
        _store.Dispose();
        SqliteConnection.ClearAllPools();

        using var again = new AgentStore(Path.Combine(_root, "agent.db"));
        await again.OpenAsync();
        (await again.GetCursorAsync(FakeTerminal.Serial)).Should().Be(42);
        again.Config.Server.GlobalUrl.Should().Be("http://server.test", "agent.json");
        again.Config.Terminals.Single().Url.Should().Be(TerminalUrl);
        again.Secrets.ServerApiKey.Should().Be("agent-key", "agent.secrets");
        if (OperatingSystem.IsWindows())
            File.ReadAllText(again.Secrets.Path).Should().Contain("dpapi-m:").And.NotContain("agent-key");
        File.ReadAllText(again.ConfigFile.Path).Should().NotContain("pass\"", "parol agent.json da turmaydi");
        again.State.SchemaVersion.Should().Be(AgentState.CurrentSchemaVersion);
        again.ServerConfigured.Should().BeTrue();
        _store = again; // DisposeAsync uchun
    }

    /// <summary>
    /// Bosqich 8 §1: v3 agent.db (sozlama State ustunlarida: manzillar, kalit, bitta terminal, kursor) agent.json yo'q holda ochilsa —
    /// sozlama agent.json + agent.secrets ga ko'chadi (rejim: RequireConfirm → button; nom «Terminal 1»), kursor TerminalCursors ga seriya
    /// bo'yicha, eski ustunlar tozalanadi (endi o'qilmaydi), kesh qoladi. v1/v2 ustun/jadval qo'shilishi ham shu yo'lda.
    /// </summary>
    [Fact]
    public async Task Legacy_v3_agent_db_settings_migrate_to_agent_json_and_secrets()
    {
        var dir = Path.Combine(_root, "legacy");
        var path = Path.Combine(dir, "agent.db");
        var log = new List<string>();
        using (var legacy = new AgentStore(path, log.Add))
        {
            await legacy.OpenAsync();
            await legacy.UpsertEmployeesAsync(_server.Employees);
            await legacy.UpdateStateAsync(s =>
            {
                s.ServerUrl = "http://server.test";
                s.LocalServerUrl = "http://192.0.2.1:5000";
                s.ApiKey = SecretProtector.Protect("agent-key");
                s.TerminalUrl = TerminalUrl;
                s.TerminalPassword = SecretProtector.Protect("pass");
                s.TerminalEnabled = true;
                s.TerminalRequireConfirm = true;
                s.TerminalSerial = FakeTerminal.Serial;
                s.TerminalLastSerial = 42;
                s.ServerId = Guid.NewGuid();
            });
        }
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(dir, AgentConfigFile.FileName));
        File.Delete(Path.Combine(dir, AgentSecrets.FileName));
        await using (var raw = new SqliteConnection($"Data Source={path}"))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            cmd.CommandText = "DROP TABLE TerminalCursors; ALTER TABLE Events DROP COLUMN TerminalSerial; ALTER TABLE State DROP COLUMN ServerId; UPDATE State SET SchemaVersion = 1;";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
        log.Clear();

        using var again = new AgentStore(path, log.Add);
        await again.OpenAsync();
        again.State.SchemaVersion.Should().Be(AgentState.CurrentSchemaVersion);
        again.State.ServerId.Should().BeNull("eski bazada ustun yo'q edi — ALTER TABLE bilan qo'shildi");
        again.Config.Server.Should().Be(new ServerConfig("http://192.0.2.1:5000", "http://server.test"));
        again.Config.Terminals.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new TerminalConfig { Serial = FakeTerminal.Serial, Name = "Terminal 1", Url = TerminalUrl, Mode = TerminalMode.Button, Enabled = true });
        again.Secrets.ServerApiKey.Should().Be("agent-key");
        again.Secrets.GetTerminalPassword(FakeTerminal.Serial).Should().Be("pass");
        again.ServerConfigured.Should().BeTrue();
        (await again.GetCursorAsync(FakeTerminal.Serial)).Should().Be(42, "kursor seriya bo'yicha TerminalCursors ga");
        (await again.GetEmployeesAsync()).Should().HaveCount(2, "kesh saqlandi");
        again.State.ApiKey.Should().BeNull("eski ustunlar tozalandi — endi o'qilmaydi");
        again.State.TerminalPassword.Should().BeNull();
        again.State.TerminalUrl.Should().BeNull();
        again.State.TerminalLastSerial.Should().Be(0);
        var json = File.ReadAllText(Path.Combine(dir, AgentConfigFile.FileName));
        json.Should().Contain("\"mode\": \"button\"").And.Contain("\"password\": \"<saqlangan>\"").And.NotContain("\"pass\"");
        File.Exists(Path.Combine(dir, AgentConfigFile.SchemaFileName)).Should().BeTrue("sxema fayli yoniga yoziladi");
        log.Should().ContainSingle(l => l.Contains("ko'chirildi") && l.Contains("1 terminal"));

        // Qayta ochish — ko'chirish takrorlanmaydi, hammasi joyida.
        again.Dispose();
        SqliteConnection.ClearAllPools();
        log.Clear();
        using var third = new AgentStore(path, log.Add);
        await third.OpenAsync();
        third.Config.Terminals.Should().ContainSingle();
        (await third.GetCursorAsync(FakeTerminal.Serial)).Should().Be(42);
        log.Should().NotContain(l => l.Contains("ko'chirildi"));
    }

    /// <summary>
    /// 0.3.5 F2 (1): o'rnatuvchi agent.json ni (server, terminal — seriyasiz, parolsiz) yangi agent birinchi ishga tushishidan OLDIN yozgan,
    /// agent.db esa eski (v3): sozlama agent.json dan, lekin eski kursor (42) seriya kalitiga va yo'q terminal paroli ko'chadi; server kaliti —
    /// agent.secrets dagisi. Birinchi tick dastlabki import (30 kun) QILMAYDI — faqat kursordan keyingi tanishlar.
    /// </summary>
    [Fact]
    public async Task Agent_json_written_before_first_start_keeps_the_old_agent_db_cursor_and_skips_the_initial_import()
    {
        await _store.UpdateStateAsync(s =>
        {
            s.ServerUrl = "http://old-server.test";
            s.ApiKey = SecretProtector.Protect("old-key");
            s.TerminalUrl = TerminalUrl;
            s.TerminalPassword = SecretProtector.Protect("pass");
            s.TerminalEnabled = true;
            s.TerminalSerial = FakeTerminal.Serial;
            s.TerminalLastSerial = 42;
        });
        var urlKey = TerminalConfig.KeyOf("", TerminalUrl);
        _store.Secrets.SetTerminalPassword(urlKey, null); // o'rnatuvchi parolni yozmagan
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(_root, "agent.db");
        await using (var raw = new SqliteConnection($"Data Source={path}"))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            cmd.CommandText = "DROP TABLE TerminalCursors; UPDATE State SET SchemaVersion = 1;"; // v3 bazasi: kursor faqat State ustunida
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var log = new List<string>();
        _store = new AgentStore(path, log.Add);
        await _store.OpenAsync();
        _store.Config.Server.Should().Be(new ServerConfig(null, "http://server.test"), "agent.json ustun");
        _store.Config.Terminals.Should().ContainSingle().Which.Serial.Should().BeEmpty("agent.json o'zgarmadi");
        _store.Secrets.ServerApiKey.Should().Be("agent-key", "agent.secrets dagi kalit — eski bazadagi emas");
        (await Cursor()).Should().Be(42, "eski kursor seriya kalitiga ko'chdi");
        _store.Secrets.GetTerminalPassword(urlKey).Should().Be("pass", "agent.secrets da yo'q edi — eski bazadan");
        _store.State.TerminalLastSerial.Should().Be(0, "eski ustunlar tozalandi");
        _store.State.TerminalPassword.Should().BeNull();
        _store.State.ApiKey.Should().BeNull();
        log.Should().ContainSingle(l => l.Contains("kursor 42 saqlandi") && l.Contains("terminal paroli ko'chirildi"));

        _clock.Now = At(18);
        for (var i = 1; i <= 42; i++)
            _terminal.Events.Add((i, "1", At(8).AddDays(-20).AddMinutes(i), null)); // eski agent allaqachon yuborgan
        _terminal.Events.Add((43, "1", At(8), null));
        _terminal.Events.Add((44, "1", At(17), null));
        var bridgeLog = new List<string>();
        using var bridge = Bridge(log: bridgeLog);
        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        tick.EventsAdded.Should().Be(2, "faqat kursordan keyingilar");
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(_clock.Now - bridge.Options.EventsLookBack, "dastlabki import (30 kun) yo'q");
        _server.Taps.Select(t => t.SerialNo).Should().Equal(43L, 44L);
        bridgeLog.Should().NotContain(l => l.Contains("dastlabki import"));
        (await Cursor()).Should().Be(44);
        _store.Secrets.GetTerminalPassword(FakeTerminal.Serial).Should().Be("pass", "seriya aniqlanib parol seriya kalitiga ko'chdi");
    }

    /// <summary>
    /// 0.3.5 F2 (3): terminal ro'yxatdan o'chirilib, o'sha qurilma (seriya) qayta qo'shilsa — kursor qolgan, tarix qayta import qilinmaydi.
    /// Seriyasi bilinmagan (manzil kalitli) terminal o'chirilsa — kursori ham o'chadi (shu manzilga boshqa qurilma qo'yilishi mumkin).
    /// </summary>
    [Fact]
    public async Task Removing_a_terminal_keeps_its_serial_cursor_so_adding_the_same_device_back_does_not_reimport_history()
    {
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8).AddDays(-3), null));
        _terminal.Events.Add((2, "1", At(8), null));
        var log = new List<string>();
        using (var first = Bridge(log: log))
            (await first.TickAsync()).EventsAdded.Should().Be(2, "birinchi ulanish — dastlabki import");
        (await Cursor()).Should().Be(2);

        var model = new AgentSettingsModel(_store, _clock, terminalClientFactory: (url, pass) => new HikTerminalClient(url, "admin", pass, new HttpClient(_terminal)));
        await model.RemoveTerminalAsync(FakeTerminal.Serial);
        _store.Config.Terminals.Should().BeEmpty();
        (await Cursor()).Should().Be(2, "seriya kursori qoladi");

        var added = await model.SaveTerminalAsync(new TerminalConfig { Url = TerminalUrl, Mode = TerminalMode.Auto }, "pass");
        added.Outcome.Should().Be(AgentTerminalOutcome.Ok, added.Error);
        added.Terminal!.Key.Should().Be(FakeTerminal.Serial, "o'sha qurilma");
        _terminal.Events.Add((3, "1", At(17), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        var queries = _terminal.EventQueriesFrom.Count;
        using var bridge = Bridge(log: log); // agent qayta ishga tushdi — xotiradagi «import qilingan» belgisi yo'q, faqat kursor
        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1, "faqat yangi tanish");
        _terminal.EventQueriesFrom.Skip(queries).Should().ContainSingle().Which.Should().Be(_clock.Now - bridge.Options.EventsLookBack, "dastlabki import qaytmadi");
        _server.Taps.Select(t => t.SerialNo).Should().Equal(1L, 2L, 3L);
        log.Should().ContainSingle(l => l.Contains("dastlabki import"));

        // Seriyasi bilinmagan terminal: kursor manzil kalitida — o'chirilsa o'chadi.
        var otherUrl = "http://192.0.2.11";
        await _store.SaveConfigAsync(c => c.WithTerminal(new TerminalConfig { Url = otherUrl, Name = "Garaj", Enabled = false }));
        var otherKey = TerminalConfig.KeyOf("", otherUrl);
        await _store.SetCursorAsync(otherKey, 7);
        await model.RemoveTerminalAsync(otherKey);
        (await _store.GetCursorAsync(otherKey)).Should().Be(0, "manzil kursori boshqa qurilmaga o'tmasin");
        (await Cursor()).Should().Be(3);
    }

    [Fact]
    public async Task Agent_db_v2_is_upgraded_in_place_keeping_cache_and_cursor()
    {
        await _store.UpsertEmployeesAsync(_server.Employees);
        await _store.SetCursorAsync(FakeTerminal.Serial, 42);
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(_root, "agent.db");
        await using (var raw = new SqliteConnection($"Data Source={path}"))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            cmd.CommandText = "ALTER TABLE State DROP COLUMN InitialLookBackDays; ALTER TABLE State DROP COLUMN ImportConfirmed; UPDATE State SET SchemaVersion = 2;";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        using var again = new AgentStore(path);
        await again.OpenAsync();
        again.State.SchemaVersion.Should().Be(AgentState.CurrentSchemaVersion);
        again.State.InitialLookBackDays.Should().Be(30, "yangi ustun standart qiymat bilan");
        again.State.ImportConfirmed.Should().BeFalse();
        (await again.GetCursorAsync(FakeTerminal.Serial)).Should().Be(42, "kursor saqlandi");
        (await again.GetEmployeesAsync()).Should().HaveCount(2, "kesh saqlandi");
        again.Secrets.ServerApiKey.Should().Be("agent-key");

        await again.UpdateStateAsync(s => { s.InitialLookBackDays = 0; s.ImportConfirmed = true; });
        again.Dispose();
        SqliteConnection.ClearAllPools();
        using var third = new AgentStore(path);
        await third.OpenAsync();
        third.Config.InitialLookBackDays.Should().Be(0, "B4 (G2): eski ustun qiymati agent.json ga ko'chdi");
        third.State.InitialLookBackDays.Should().Be(AgentConfig.DefaultInitialLookBackDays, "ko'chgach ustun standartga qaytdi");
        third.State.ImportConfirmed.Should().BeTrue();
        _store = third; // DisposeAsync uchun
    }

    [Fact]
    public async Task Agent_db_is_separate_from_desktop_db()
    {
        AgentStore.PathOf(new AppPaths(_root)).Should().Be(Path.Combine(_root, "agent.db"));
        File.Exists(Path.Combine(_root, "oylik.db")).Should().BeFalse("desktop bazasi yaratilmaydi");
        using var bridge = Bridge();
        await bridge.TickAsync();
        File.Exists(Path.Combine(_root, "oylik.db")).Should().BeFalse();
    }

    private static TerminalCommandDto Cmd(TerminalCommandType type, Guid? employeeId, string? payload = null) =>
        new(Guid.NewGuid(), type, employeeId, TerminalCommandStatus.Pending, DateTimeOffset.UtcNow, PayloadBase64: payload);

    // ---------- Soxta server ----------

    // ---------- 0.3.4 A4: qayta ulanish — server eski kalitni bekor qiladi ----------

    private static ServerException Unauthorized() => new(HttpStatusCode.Unauthorized, "401 Unauthorized");

    /// <summary>Kalit bekor qilingan (boshqa joydan qayta ulanilgan / o'chirilgan) — xom «401» emas, nima qilish kerakligi; tray xato ko'rsatadi.</summary>
    [Fact]
    public async Task Revoked_key_is_reported_with_what_to_do_not_a_raw_401()
    {
        _server.Fail = Unauthorized;
        using var bridge = Bridge();

        var tick = await bridge.TickAsync();

        tick.ServerError.Should().Be(AgentBridge.RevokedKeyError);
        bridge.Status.SyncError.Should().Be(AgentBridge.RevokedKeyError).And.Contain("qaytadan ulaning").And.NotContain("401");
    }

    /// <summary>
    /// Tick davomida qaytadan ulanildi (JOIN yangi kalitni saqladi, server eskisini bekor qildi) — eski kalit bilan kelgan 401 ko'rsatilmaydi;
    /// keyingi tick yangi kalit bilan, xatosiz. <paramref name="trayProcess"/> — xizmat rejimi: kalitni tray (boshqa jarayon, o'z AgentStore'i) yozadi.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Old_key_error_during_a_rejoin_is_not_shown(bool trayProcess)
    {
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        using var tray = trayProcess ? new AgentStore(Path.Combine(_root, "agent.db")) : null;
        if (tray is not null)
            await tray.OpenAsync();
        _server.Fail = () =>
        {
            (tray ?? _store).Secrets.SetServerApiKey("yangi-kalit"); // Sozlamalar → JOIN tick davomida
            _server.Fail = null;
            return Unauthorized();
        };

        var tick = await bridge.TickAsync();

        tick.ServerError.Should().BeNull("eski kalit xatosi eskirgan");
        bridge.Status.SyncError.Should().BeNull();
        log.Should().Contain(l => l.Contains("server kaliti almashdi", StringComparison.Ordinal));

        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull("yangi kalit bilan");
        bridge.Status.SyncError.Should().BeNull();
    }

    private sealed class FakeServer : IAgentServer
    {
        public bool Down { get; set; }

        /// <summary>Har so'rovda chaqiriladi: istisno qaytarsa — so'rov shu bilan yiqiladi (masalan, 401).</summary>
        public Func<Exception?>? Fail { get; set; }
        public Guid AgentId { get; } = Guid.NewGuid();
        public List<EmployeeDto> Employees { get; } = [];
        public List<AttendanceEventDto> Events { get; } = [];
        public List<TerminalCommandDto> Pending { get; } = [];
        public Dictionary<Guid, (string? Error, string? Result)> Results { get; } = [];
        public List<TerminalStatusDto> Statuses { get; } = [];
        public Dictionary<Guid, EmployeeFaceDto> Faces { get; } = [];
        public List<Guid> FaceGets { get; } = [];
        public List<Guid> FacePuts { get; } = [];
        public TimeProvider Clock { get; set; } = TimeProvider.System;

        public string HubBaseUrl => "http://server.test";

        private void Check()
        {
            if (Down)
                throw new HttpRequestException("server yo'q");
            if (Fail?.Invoke() is { } ex)
                throw ex;
        }

        public Task<IReadOnlyList<EmployeeDto>> GetEmployeesAsync(DateTimeOffset? updatedSince, CancellationToken ct)
        {
            Check();
            return Task.FromResult<IReadOnlyList<EmployeeDto>>(Employees.Where(e => updatedSince is null || e.UpdatedAt >= updatedSince).ToList());
        }

        public Task<PutEmployeesResult> PutEmployeesAsync(IReadOnlyList<EmployeeDto> employees, CancellationToken ct)
        {
            Check();
            var changed = 0;
            var skipped = 0;
            foreach (var e in employees)
            {
                if (e.TabelNo is null || Employees.Any(x => x.Id == e.Id || x.TabelNo == e.TabelNo))
                {
                    skipped++;
                    continue;
                }
                Employees.Add(e);
                changed++;
            }
            return Task.FromResult(new PutEmployeesResult(changed, skipped));
        }

        public Task<PostEventsResponse> PostEventsAsync(IReadOnlyList<AttendanceEventDto> events, CancellationToken ct)
        {
            Check();
            var accepted = new List<Guid>();
            var duplicate = new List<Guid>();
            foreach (var e in events)
            {
                if (Events.Any(x => x.Id == e.Id))
                    duplicate.Add(e.Id);
                else
                {
                    Events.Add(e);
                    accepted.Add(e.Id);
                }
            }
            return Task.FromResult(new PostEventsResponse(accepted, duplicate));
        }

        public Task<IReadOnlyList<TerminalCommandDto>> GetPendingCommandsAsync(CancellationToken ct)
        {
            Check();
            var list = Pending.Select(c => c with { Status = TerminalCommandStatus.Running }).ToList();
            Pending.Clear();
            return Task.FromResult<IReadOnlyList<TerminalCommandDto>>(list);
        }

        public Task PostCommandResultAsync(Guid id, TerminalCommandResultRequest result, CancellationToken ct)
        {
            Check();
            Results[id] = (result.Error, result.ResultBase64);
            return Task.CompletedTask;
        }

        public Task<TerminalStatusDto> PutTerminalStatusAsync(TerminalStatusDto status, CancellationToken ct)
        {
            Check();
            Statuses.Add(status);
            return Task.FromResult(status with { ReportedAt = DateTimeOffset.UtcNow, AgentId = AgentId });
        }

        public Task<EmployeeFaceDto?> GetFaceAsync(Guid employeeId, CancellationToken ct)
        {
            Check();
            FaceGets.Add(employeeId);
            return Task.FromResult(Faces.GetValueOrDefault(employeeId));
        }

        /// <summary>Haqiqiy server kabi: mavjud yuz ustiga yozilmaydi — eski yuz (eski UpdatedAt) qaytadi.</summary>
        public Task<EmployeeFaceDto> PutFaceAsync(Guid employeeId, byte[] jpeg, CancellationToken ct)
        {
            Check();
            FacePuts.Add(employeeId);
            if (!Faces.TryGetValue(employeeId, out var face))
                Faces[employeeId] = face = new EmployeeFaceDto(employeeId, Convert.ToBase64String(jpeg), Clock.GetUtcNow());
            return Task.FromResult(face);
        }

        // ---------- API v2 §6 (Bosqich 8): terminallar nusxasi, holat, xom tanishlar — server qarori soddalashtirilgan ----------

        /// <summary>Oxirgi PUT ro'yxati (seriya bo'yicha).</summary>
        public Dictionary<string, Oylik.Contracts.V2.TerminalConfigDto> Terminals { get; } = [];
        public int TerminalPuts { get; private set; }
        /// <summary>Holati yuborilgan seriyalar (taps uchun shart) va oxirgi holatlar.</summary>
        public Dictionary<string, Oylik.Contracts.V2.TerminalStatusV2Dto> TerminalStatuses { get; } = [];
        public List<Oylik.Contracts.V2.TapDto> Taps { get; } = [];
        /// <summary>Server tomonida «takror» hisoblanadigan kalitlar (seriya, SerialNo, vaqt).</summary>
        public HashSet<(string, long, long)> SeenTaps { get; } = [];
        /// <summary>Testda: serverga yetib borgan tanishlar soni (xodim topilmaganlar Unknown).</summary>
        public List<Oylik.Contracts.V2.PostTapsResponse> TapResponses { get; } = [];

        public Task<IReadOnlyList<Oylik.Contracts.V2.TerminalViewDto>> PutTerminalsAsync(IReadOnlyList<Oylik.Contracts.V2.TerminalConfigDto> terminals, CancellationToken ct)
        {
            Check();
            TerminalPuts++;
            Terminals.Clear();
            foreach (var t in terminals)
            {
                if (string.IsNullOrWhiteSpace(t.Serial))
                    throw new ServerException(HttpStatusCode.BadRequest, "Terminal seriyasi noto'g'ri.");
                Terminals[t.Serial] = t;
            }
            foreach (var gone in TerminalStatuses.Keys.Where(k => !Terminals.ContainsKey(k)).ToList())
                TerminalStatuses.Remove(gone);
            return Task.FromResult<IReadOnlyList<Oylik.Contracts.V2.TerminalViewDto>>(Terminals.Values
                .Select(t => new Oylik.Contracts.V2.TerminalViewDto(t, TerminalStatuses.GetValueOrDefault(t.Serial), AgentId, "agent", Clock.GetUtcNow())).ToList());
        }

        public Task PostTerminalStatusAsync(IReadOnlyList<Oylik.Contracts.V2.TerminalStatusV2Dto> statuses, CancellationToken ct)
        {
            Check();
            foreach (var s in statuses)
            {
                if (!Terminals.ContainsKey(s.Serial))
                    throw new ServerException(HttpStatusCode.BadRequest, $"Terminal ro'yxatda yo'q (avval PUT terminals): {s.Serial}");
                TerminalStatuses[s.Serial] = s;
            }
            return Task.CompletedTask;
        }

        public Task<Oylik.Contracts.V2.PostTapsResponse> PostTapsAsync(IReadOnlyList<Oylik.Contracts.V2.TapDto> taps, CancellationToken ct)
        {
            Check();
            var accepted = new List<long>();
            var duplicate = new List<long>();
            var unknown = new List<long>();
            var skipped = new List<long>();
            foreach (var t in taps)
            {
                if (!TerminalStatuses.ContainsKey(t.TerminalSerial))
                    throw new ServerException(HttpStatusCode.BadRequest, $"Terminal holati (DeviceId) hali yuborilmagan: {t.TerminalSerial}");
                if (!SeenTaps.Add((t.TerminalSerial, t.SerialNo, t.OccurredAt.UtcTicks)))
                {
                    duplicate.Add(t.SerialNo);
                    continue;
                }
                if (!t.FaceOk)
                {
                    skipped.Add(t.SerialNo);
                    continue;
                }
                if (!Employees.Any(e => e.TabelNo == t.EmployeeNo))
                {
                    SeenTaps.Remove((t.TerminalSerial, t.SerialNo, t.OccurredAt.UtcTicks)); // xodim kelgach qayta yuboriladi
                    unknown.Add(t.SerialNo);
                    continue;
                }
                Taps.Add(t);
                accepted.Add(t.SerialNo);
            }
            var response = new Oylik.Contracts.V2.PostTapsResponse(accepted, duplicate, unknown, skipped);
            TapResponses.Add(response);
            return Task.FromResult(response);
        }
    }

    // ---------- Soxta Hikvision ISAPI ----------

    private sealed class FakeTerminal : HttpMessageHandler
    {
        public const string Serial = "BRIDGESERIAL1";

        public string SerialNo { get; set; } = Serial;
        /// <summary>Terminal soati = agent soati + shu farq (/ISAPI/System/time).</summary>
        public TimeSpan ClockOffset { get; set; }
        public int TimeSets { get; private set; }
        public Func<DateTimeOffset>? Now { get; set; }
        public bool Online { get; set; } = true;
        public Dictionary<string, (string Name, bool Enabled)> Users { get; } = [];
        public HashSet<string> FacedUsers { get; } = [];
        public Dictionary<string, byte[]> Faces { get; } = [];
        public List<(long Serial, string EmployeeNo, DateTimeOffset Time, string? Status)> Events { get; } = [];
        /// <summary>Oxirgi AcsEvent so'rovining startTime — qancha orqadan so'ralgani (dastlabki import tekshiruvi).</summary>
        public List<DateTimeOffset> EventQueriesFrom { get; } = [];
        /// <summary>W: haqiqiy terminal kabi faqat so'ralgan oraliqdagi voqealarni qaytaradi (standart — hammasi, eski testlar uchun).</summary>
        public bool FilterByTime { get; set; }
        public string? AttendanceMode { get; private set; }
        public byte[] CaptureJpeg { get; set; } = [0xFF, 0xD8];
        /// <summary>F6: FaceDataRecord (yuz yuklash) chaqiriqlari soni.</summary>
        public int FaceUploads { get; private set; }
        /// <summary>G6-lite: to'liq foydalanuvchilar ro'yxati so'rovlari; terminal ismni saqlashda o'zgartirishi (kesish, belgilar).</summary>
        public int UserLists { get; private set; }
        public Func<string, string>? NameTransform { get; set; }
        /// <summary>Shu tartib raqamli to'liq ro'yxat so'rovi (<see cref="UserLists"/>) 500 bilan qaytadi — bir martalik o'qish xatosi.</summary>
        public int? FailUserListAt { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!Online)
                throw new HttpRequestException("unreachable");
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path.EndsWith("/ISAPI/System/deviceInfo", StringComparison.Ordinal))
                return Text($"<DeviceInfo><model>DS-TEST</model><serialNumber>{SerialNo}</serialNumber><firmwareVersion>V1</firmwareVersion><deviceName>T</deviceName></DeviceInfo>", "application/xml");
            if (path.EndsWith("/ISAPI/System/time", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put)
                {
                    // Soat qo'yildi: terminal vaqti = yozilgan vaqt → farq = yozilgan − hozir
                    var start = body.IndexOf("<localTime>", StringComparison.Ordinal) + "<localTime>".Length;
                    var written = DateTimeOffset.Parse(body[start..body.IndexOf("</localTime>", StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
                    ClockOffset = written - (Now?.Invoke() ?? DateTimeOffset.UtcNow);
                    TimeSets++;
                    return Text("<ResponseStatus><statusCode>1</statusCode></ResponseStatus>", "application/xml");
                }
                return Text($"<Time><timeMode>manual</timeMode><localTime>{((Now?.Invoke() ?? DateTimeOffset.UtcNow) + ClockOffset).ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)}</localTime></Time>", "application/xml");
            }
            if (path.EndsWith("/ISAPI/AccessControl/AcsEvent", StringComparison.Ordinal))
            {
                DateTimeOffset from, to;
                using (var q = JsonDocument.Parse(body))
                {
                    var cond = q.RootElement.GetProperty("AcsEventCond");
                    from = DateTimeOffset.Parse(cond.GetProperty("startTime").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                    to = DateTimeOffset.Parse(cond.GetProperty("endTime").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                    EventQueriesFrom.Add(from);
                }
                var list = Events.Where(e => !FilterByTime || (e.Time >= from && e.Time <= to)).Select(e => new Dictionary<string, object?>
                {
                    ["serialNo"] = e.Serial, ["employeeNoString"] = e.EmployeeNo, ["name"] = "X",
                    ["time"] = e.Time.ToString("yyyy-MM-ddTHH:mm:sszzz"), ["attendanceStatus"] = e.Status,
                }).ToList();
                return Text(JsonSerializer.Serialize(new { AcsEvent = new { numOfMatches = list.Count, responseStatusStrg = "OK", InfoList = list } }), "application/json");
            }
            if (path.EndsWith("/ISAPI/AccessControl/UserInfo/Search", StringComparison.Ordinal))
            {
                using var q = JsonDocument.Parse(body);
                var cond = q.RootElement.GetProperty("UserInfoSearchCond");
                if (cond.TryGetProperty("EmployeeNoList", out var byNo))
                {
                    var no = byNo[0].GetProperty("employeeNo").GetString()!;
                    return Text(JsonSerializer.Serialize(new { UserInfoSearch = new { numOfMatches = Users.ContainsKey(no) ? 1 : 0 } }), "application/json");
                }
                if (++UserLists == FailUserListAt)
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("busy") };
                var all =Users.Select(u => new { employeeNo = u.Key, name = u.Value.Name, Valid = new { enable = u.Value.Enabled }, numOfFace = Faces.ContainsKey(u.Key) || FacedUsers.Contains(u.Key) ? 1 : 0 }).ToList();
                return Text(JsonSerializer.Serialize(new { UserInfoSearch = new { numOfMatches = all.Count, responseStatusStrg = "OK", UserInfo = all } }), "application/json");
            }
            if (path.EndsWith("/ISAPI/AccessControl/UserInfo/Record", StringComparison.Ordinal) || path.EndsWith("/ISAPI/AccessControl/UserInfo/Modify", StringComparison.Ordinal))
            {
                using var q = JsonDocument.Parse(body);
                var u = q.RootElement.GetProperty("UserInfo");
                var name = u.GetProperty("name").GetString()!;
                Users[u.GetProperty("employeeNo").GetString()!] = (NameTransform?.Invoke(name) ?? name, u.GetProperty("Valid").GetProperty("enable").GetBoolean());
                return Text("{}", "application/json");
            }
            if (path.EndsWith("/ISAPI/AccessControl/UserInfo/Delete", StringComparison.Ordinal))
            {
                using var q = JsonDocument.Parse(body);
                foreach (var e in q.RootElement.GetProperty("UserInfoDelCond").GetProperty("EmployeeNoList").EnumerateArray())
                {
                    var no = e.GetProperty("employeeNo").GetString()!;
                    Users.Remove(no);
                    Faces.Remove(no);
                    FacedUsers.Remove(no);
                }
                return Text("{}", "application/json");
            }
            if (path.EndsWith("/ISAPI/AccessControl/Configuration/attendanceMode", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get)
                    return Text(JsonSerializer.Serialize(new { AttendanceMode = new { mode = AttendanceMode ?? "disable" } }), "application/json");
                using var q = JsonDocument.Parse(body);
                AttendanceMode = q.RootElement.GetProperty("AttendanceMode").GetProperty("mode").GetString();
                return Text("{}", "application/json");
            }
            if (path.Contains("/ISAPI/AccessControl/keyCfg/", StringComparison.Ordinal))
                return Text("{}", "application/json");
            if (path.EndsWith("/ISAPI/Intelligent/FDLib/FDSearch/Delete", StringComparison.Ordinal))
                return Text("{}", "application/json");
            if (path.EndsWith("/ISAPI/Intelligent/FDLib/FDSearch", StringComparison.Ordinal))
            {
                var fpid = JsonDocument.Parse(body).RootElement.GetProperty("FPID").GetString()!;
                return Faces.ContainsKey(fpid)
                    ? Text(JsonSerializer.Serialize(new { numOfMatches = 1, MatchList = new[] { new { FPID = fpid, faceURL = $"/LOCALS/pic/{fpid}.jpg" } } }), "application/json")
                    : Text(JsonSerializer.Serialize(new { numOfMatches = 0 }), "application/json");
            }
            if (path.StartsWith("/LOCALS/pic/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Faces[Path.GetFileNameWithoutExtension(path)]) };
            if (path.EndsWith("/ISAPI/Intelligent/FDLib/FaceDataRecord", StringComparison.Ordinal))
            {
                // multipart: JSON qismi (FPID) + image/jpeg qismi — qo'lda ajratamiz (boundary Content-Type'da).
                var raw = await request.Content!.ReadAsByteArrayAsync(ct);
                var boundary = request.Content.Headers.ContentType!.Parameters.Single(p => p.Name == "boundary").Value!.Trim('"');
                var parts = SplitMultipart(raw, boundary);
                var json = parts.Single(p => p.Headers.Contains("application/json"));
                var fpid = JsonDocument.Parse(json.Body).RootElement.GetProperty("FPID").GetString()!;
                Faces[fpid] = parts.Single(p => p.Headers.Contains("image/jpeg")).Body;
                FaceUploads++;
                return Text("{\"statusCode\":1,\"statusString\":\"ok\"}", "application/json");
            }
            if (path.EndsWith("/ISAPI/AccessControl/CaptureFaceData", StringComparison.Ordinal))
                return Text($"<CaptureFaceData><captureProgress>100</captureProgress><faceDataUrl>http://{request.RequestUri.Host}/face.jpg</faceDataUrl></CaptureFaceData>", "application/xml");
            if (path.EndsWith("/face.jpg", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(CaptureJpeg) };
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(path) };
        }

        private static List<(string Headers, byte[] Body)> SplitMultipart(byte[] raw, string boundary)
        {
            var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
            var result = new List<(string, byte[])>();
            var pos = IndexOf(raw, delimiter, 0);
            while (pos >= 0)
            {
                var start = pos + delimiter.Length;
                if (start + 2 <= raw.Length && raw[start] == '-' && raw[start + 1] == '-')
                    break; // yakuniy "--boundary--"
                start += 2; // CRLF
                var next = IndexOf(raw, delimiter, start);
                if (next < 0)
                    break;
                var headerEnd = IndexOf(raw, "\r\n\r\n"u8.ToArray(), start);
                var headers = Encoding.ASCII.GetString(raw, start, headerEnd - start);
                var bodyStart = headerEnd + 4;
                var bodyEnd = next - 2; // CRLF oldidan
                result.Add((headers, raw[bodyStart..bodyEnd]));
                pos = next;
            }
            return result;
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int from)
        {
            for (var i = from; i <= haystack.Length - needle.Length; i++)
            {
                var ok = true;
                for (var j = 0; j < needle.Length; j++)
                    if (haystack[i + j] != needle[j]) { ok = false; break; }
                if (ok)
                    return i;
            }
            return -1;
        }

        private static HttpResponseMessage Text(string body, string type) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };
    }
}
