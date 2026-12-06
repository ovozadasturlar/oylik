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
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private AgentBridge Bridge(AgentBridgeOptions? options = null, List<string>? log = null) => new(_store, _clock, options,
        serverFactory: _ => _server,
        terminalFactory: (url, pass) => new HikTerminalClient(url, "admin", pass, new HttpClient(_terminal)),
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
        tick.EmployeesWritten.Should().Be(2);
        _terminal.Users["1"].Should().Be(("Олим ака", true));
        _terminal.Users["2"].Should().Be(("Санжар", false), "nofaol — terminalda bloklanadi, yuzi qoladi");
        _terminal.Faces["1"].Should().Equal(jpeg, "yangi terminalga birinchi yozuvda serverdagi yuz ham ketadi");
        _terminal.Faces.Should().NotContainKey("2", "nofaol xodimga yuz yuklanmaydi");
        _store.State.EmployeesSyncedAt.Should().Be(_clock.Now.AddDays(-1).ToUniversalTime());
        _store.Config.Terminals.Single().Serial.Should().Be(FakeTerminal.Serial, "seriya aniqlanib agent.json ga yozildi");
        _store.Secrets.GetTerminalPassword(FakeTerminal.Serial).Should().Be("pass", "parol manzil kalitidan seriya kalitiga ko'chdi");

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
    }

    // ---------- Voqealar: terminal → agent qarori → server ----------

    [Fact]
    public async Task Terminal_events_get_in_out_decided_by_agent_and_reach_the_server_once()
    {
        using var bridge = Bridge();
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8, 0), null));
        _terminal.Events.Add((2, "1", At(8, 1), null)); // bir kelishdagi takror tanish
        _terminal.Events.Add((3, "1", At(17, 0), null));
        _terminal.Events.Add((4, "9", At(9, 0), null)); // serverda yo'q tabel
        _terminal.Events.Add((5, "2", At(9, 0), "checkOut")); // qo'lda rejim: xodim Ketish tanladi (nofaol xodim ham yoziladi)
        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(3);
        tick.EventsSent.Should().Be(3);
        (await Cursor()).Should().Be(5, "kursor noma'lum tabel voqeasidan ham o'tadi");

        var sent = _server.Events.OrderBy(e => e.OccurredAt).ToList();
        sent.Select(e => (e.EmployeeId, e.Type)).Should().Equal(
            (Olim, AttendanceType.In), (Sanjar, AttendanceType.Out), (Olim, AttendanceType.Out));
        sent[0].Id.Should().Be(AgentAttendance.EventId(FakeTerminal.Serial, 1), "deterministik Id");
        sent[0].DeviceId.Should().Be(AgentAttendance.DeviceId(FakeTerminal.Serial));
        bridge.Status.TodayEvents.Should().Be(3);

        // Qayta tick — hech narsa takrorlanmaydi.
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(0);
        tick.EventsSent.Should().Be(0);

        // Server yo'q — outbox'da qoladi, server qaytganda ketadi; almashinuv davom etadi (oxirgi Ketdi → Keldi).
        _server.Down = true;
        _terminal.Events.Add((6, "1", At(19, 0), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(0);
        tick.ServerError.Should().NotBeNull();
        bridge.Status.SyncError.Should().NotBeNull();
        (await _store.GetUnsentEventsAsync(10)).Should().ContainSingle().Which.Type.Should().Be(AttendanceType.In);

        _server.Down = false;
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsSent.Should().Be(1);
        tick.ServerError.Should().BeNull();
        _server.Events.Should().HaveCount(4);
        (await _store.GetUnsentEventsAsync(10)).Should().BeEmpty();
    }

    [Fact]
    public void Decide_toggles_per_employee_and_respects_explicit_status()
    {
        var olim = new AgentEmployee { Id = Olim, TabelNo = 1, FullName = "Олим", IsActive = true };
        var byTabel = new Dictionary<int, AgentEmployee> { [1] = olim };
        var last = new Dictionary<Guid, AgentEvent>();
        var events = new List<TerminalEvent>
        {
            new(10, "1", "Олим", At(8, 0), null),
            new(11, "1", "Олим", At(8, 1), null),          // takror — o'tkaziladi
            new(12, "1", "Олим", At(8, 1, 30), null, "checkOut"), // qo'lda: boshqa status — yoziladi
            new(13, "1", "Олим", At(8, 2), null, "checkOut"),     // qo'lda: bir xil status takrori — o'tkaziladi
            new(14, "1", "Олим", At(12, 0), null),         // avto: oxirgi Ketdi → Keldi
        };
        var d = AgentAttendance.Decide("S1", events, afterSerial: 0, byTabel, last, At(13));
        d.Events.Select(e => (e.TerminalSerialNo, e.Type)).Should().Equal((10L, AttendanceType.In), (12L, AttendanceType.Out), (14L, AttendanceType.In));
        d.LastSerial.Should().Be(14);
        d.Duplicates.Should().Be(2);
        d.UnknownTabel.Should().Be(0);
        AgentAttendance.EventId("S1", 10).Should().Be(AgentAttendance.EventId("S1", 10)).And.NotBe(AgentAttendance.EventId("S2", 10));
    }

    /// <summary>
    /// Voqea Id ESKI desktop importi (16.11 build, PayrollService.Terminal.cs: <c>hik-event:{deviceId}:{SerialNo}</c>,
    /// deviceId = <c>hik-terminal:{seriya}</c>) bilan bir xil bo'lishi SHART — aks holda eski agentdan o'tishda 30 kunlik tiklash
    /// importi o'sha voqealarni takrorlaydi (server takrorni faqat Id bo'yicha rad etadi). Eski formula shu yerda alohida
    /// yozilgan + qo'lda hisoblangan Guid: formula o'zgarsa test tushadi.
    /// </summary>
    [Fact]
    public void EventId_matches_legacy_desktop_import_formula()
    {
        static Guid LegacyGuid(string key) => new(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(key)));
        var legacyDeviceId = LegacyGuid("hik-terminal:DS-DEMO-0001");
        var legacyEventId = LegacyGuid($"hik-event:{legacyDeviceId}:7");

        AgentAttendance.DeviceId("DS-DEMO-0001").Should().Be(legacyDeviceId).And.Be(Guid.Parse("fa1fc738-4840-91d9-71a2-4d0dc13c7b3d"));
        AgentAttendance.EventId("DS-DEMO-0001", 7).Should().Be(legacyEventId).And.Be(Guid.Parse("18645e4c-8441-9801-7e76-3f802d210f51"));
        AgentAttendance.EventId("DS-DEMO-0001", 8).Should().NotBe(legacyEventId);
    }

    [Fact]
    public void Decide_keeps_employees_independent_skips_cursor_and_unknown_and_restarts_after_clock_jump()
    {
        var olim = new AgentEmployee { Id = Olim, TabelNo = 1, FullName = "Олим", IsActive = true };
        var sanjar = new AgentEmployee { Id = Sanjar, TabelNo = 2, FullName = "Санжар", IsActive = true };
        var byTabel = new Dictionary<int, AgentEmployee> { [1] = olim, [2] = sanjar };
        var last = new Dictionary<Guid, AgentEvent>
        {
            // Oldingi tick'dan: Olim Keldi 07:50 (bazadagi tarix) — shu tick'dagi 08:00 tanish 10 daqiqa keyin → Ketdi.
            [Olim] = new AgentEvent { Id = Guid.NewGuid(), EmployeeId = Olim, TabelNo = 1, Type = AttendanceType.In, OccurredAt = At(7, 50), TerminalSerialNo = 5 },
        };
        var events = new List<TerminalEvent>
        {
            new(5, "1", "Олим", At(7, 50), null),             // kursor (afterSerial=5) — o'tkaziladi
            new(6, "1", "Олим", At(8, 0), null),              // Olim: oxirgi Keldi → Ketdi
            new(7, "2", "Санжар", At(8, 0, 30), null),        // Sanjar: tarix yo'q → Keldi (Olim bilan aralashmaydi)
            new(8, "2", "Санжар", At(8, 1), null),            // Sanjar: takror — o'tkaziladi
            new(9, "A7", "Noto'g'ri", At(8, 2), null),        // raqam emas — noma'lum
            new(10, "3", "Yo'q", At(8, 3), null),             // serverda yo'q tabel — noma'lum
            new(11, "1", "Олим", At(7, 0), null),             // vaqt orqaga (terminal soati tuzatildi): tarixdan emas, Keldi'dan
        };
        var d = AgentAttendance.Decide("S1", events, afterSerial: 5, byTabel, last, At(9));
        d.Events.Select(e => (e.TabelNo, e.TerminalSerialNo, e.Type)).Should().Equal(
            (1, 6L, AttendanceType.Out), (2, 7L, AttendanceType.In), (1, 11L, AttendanceType.In));
        d.LastSerial.Should().Be(11);
        d.UnknownTabel.Should().Be(2);
        d.Duplicates.Should().Be(1);
        d.Events.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        d.Events.All(e => e.Id == AgentAttendance.EventId("S1", e.TerminalSerialNo)).Should().BeTrue();

        // Takroriy tabel (ko'p-zavod to'qnashuvi) — ikkalasi ham indeksdan chiqadi, log uchun ro'yxat.
        var (index, duplicates) = AgentAttendance.IndexByTabel([olim, sanjar, new AgentEmployee { Id = Guid.NewGuid(), TabelNo = 1, FullName = "Boshqa", IsActive = true }]);
        index.Keys.Should().Equal(2);
        duplicates.Should().Equal(1);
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
        var delete = Cmd(TerminalCommandType.DeleteUser, Sanjar);
        var mode = Cmd(TerminalCommandType.SetMode, null, Convert.ToBase64String(Encoding.UTF8.GetBytes("true")));
        var unknown = Cmd(TerminalCommandType.CaptureFace, Guid.NewGuid());
        _server.Pending.AddRange([upload, delete, mode, unknown]);

        _clock.Now += TimeSpan.FromSeconds(5);
        var tick = await bridge.TickAsync();
        tick.CommandsRun.Should().Be(4);
        _server.Results[upload.Id].Error.Should().BeNull();
        _terminal.Faces["1"].Should().Equal(jpeg);
        _server.Results[delete.Id].Error.Should().BeNull();
        _terminal.Users.Should().NotContainKey("2");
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

        // O'chirilgan xodim o'zgarmaguncha qayta yozilmaydi.
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(0);
        _terminal.Users.Should().NotContainKey("2");

        // PushAll: hamma qayta yoziladi, serverdagi yuzlar ham.
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(jpeg), _clock.Now);
        _terminal.Faces.Clear();
        var pushAll = Cmd(TerminalCommandType.PushAll, null);
        _server.Pending.Add(pushAll);
        _clock.Now += TimeSpan.FromSeconds(5);
        (await bridge.TickAsync()).CommandsRun.Should().Be(1);
        _server.Results[pushAll.Id].Error.Should().BeNull();
        _terminal.Users.Should().ContainKeys("1", "2");
        _terminal.Faces["1"].Should().Equal(jpeg);

        // WipeUsers: terminal tozalanadi, keyingi tick faol xodimlarni serverdagi yuzlari bilan qayta yozadi (terminal — serverning ko'zgusi).
        var wipe = Cmd(TerminalCommandType.WipeUsers, null);
        _server.Pending.Add(wipe);
        _clock.Now += TimeSpan.FromSeconds(5);
        tick = await bridge.TickAsync();
        _server.Results[wipe.Id].Error.Should().BeNull();
        tick.EmployeesWritten.Should().Be(2, "shu tick'da qayta yoziladi");
        _terminal.Users.Should().ContainKeys("1", "2");
        _terminal.Faces.Should().HaveCount(1).And.ContainKey("1", "serverdagi yuz qaytarildi; nofaol 2 da yuz yo'q");
        _terminal.Faces["1"].Should().Equal(jpeg);

        // Yangi terminal (imzolar tozalangan): birinchi yozuvda serverdagi yangi yuz versiyasi ketadi.
        var newer = new byte[] { 0xFF, 0xD8, 7 };
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(newer), _clock.Now.AddMinutes(1));
        await _store.ResetTerminalWritesAsync();
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).EmployeesWritten.Should().Be(2);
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
    }

    // ---------- Holat hisoboti ----------

    [Fact]
    public async Task Status_is_reported_on_change_and_every_interval()
    {
        using var bridge = Bridge();
        _terminal.Users["5"] = ("Qadimgi", true);
        _terminal.FacedUsers.Add("5");
        var tick = await bridge.TickAsync();
        tick.StatusReported.Should().BeTrue();
        var st = _server.Statuses.Single();
        st.Online.Should().BeTrue();
        st.Serial.Should().Be(FakeTerminal.Serial);
        st.Model.Should().Be("DS-TEST");
        st.FacedTabels.Should().Equal(5);
        st.UserCount.Should().Be(3, "terminalda 5 + yozilgan 1, 2");
        st.AgentName.Should().NotBeNullOrEmpty();
        st.RequireConfirm.Should().BeFalse("terminal avto rejimda (disable)");
        _store.State.LastStatusReportAt.Should().Be(_clock.GetUtcNow());

        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).StatusReported.Should().BeFalse("oraliq o'tmadi, o'zgarish yo'q");

        _terminal.Online = false;
        _clock.Now += TimeSpan.FromSeconds(10);
        (await bridge.TickAsync()).StatusReported.Should().BeTrue("holat o'zgardi — darhol");
        _server.Statuses[^1].Online.Should().BeFalse();
        _server.Statuses[^1].Error.Should().NotBeNullOrEmpty();
        _server.Statuses[^1].RequireConfirm.Should().BeNull("oflayn — rejim noma'lum");

        _clock.Now += bridge.Options.StatusInterval;
        (await bridge.TickAsync()).StatusReported.Should().BeTrue("oraliq o'tdi");
        _server.Statuses.Should().HaveCount(3);
    }

    // ---------- Import: terminal → server ----------

    [Fact]
    public async Task Unknown_terminal_users_are_created_on_server_and_their_events_map()
    {
        using var bridge = Bridge();
        _terminal.Users["7"] = ("Нодир", true);
        _terminal.Users["A1"] = ("Noto'g'ri", true);
        var tick = await bridge.TickAsync();
        tick.Import.Should().Be(new AgentImportSummary(1, 2, 1), "7 — yangi, 1/2 — shu tick'da yozilgan (bor), A1 — o'tkazildi");
        var created = _server.Employees.Single(e => e.TabelNo == "7");
        created.FullName.Should().Be("Нодир");
        (await _store.GetEmployeesAsync()).Should().Contain(e => e.TabelNo == 7 && e.WrittenSignature != null, "terminalda bor — qayta yozilmaydi");

        _terminal.Events.Add((1, "7", _clock.Now.AddMinutes(-5), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        _server.Events.Single().EmployeeId.Should().Be(created.Id);

        // Server rad etgan (band tabel) — log, lekin tick davom etadi.
        _clock.Now += bridge.Options.StatusInterval;
        (await bridge.TickAsync()).Import.Should().Be(new AgentImportSummary(0, 3, 1));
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
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(_clock.Now - TimeSpan.FromDays(AgentState.DefaultInitialLookBackDays));
        _store.State.InitialLookBackDays.Should().Be(30, "standart");
        (await Cursor()).Should().Be(5);
        log.Should().Contain("Terminaldan dastlabki import: 5 voqea (30 kun)");
        var nodir = _server.Employees.Single(e => e.TabelNo == "7").Id;
        _server.Events.Select(e => (e.EmployeeId, e.Type)).Should().Equal(
            (Olim, AttendanceType.In), (Olim, AttendanceType.Out), (nodir, AttendanceType.In), (Olim, AttendanceType.In), (Olim, AttendanceType.Out));
        (await _store.GetUnsentEventsAsync(10)).Should().BeEmpty();

        // Ikkinchi poll — oddiy oynada (2 kun), takror yo'q.
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(0);
        tick.EventsSent.Should().Be(0);
        _terminal.EventQueriesFrom[^1].Should().Be(_clock.Now - bridge.Options.EventsLookBack);
        _server.Events.Should().HaveCount(5);
    }

    [Fact]
    public async Task Initial_import_waits_for_the_server_and_treats_duplicates_as_delivered()
    {
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8).AddDays(-2), null));
        _terminal.Events.Add((2, "1", At(9), null));
        // Serverda 1-voqea allaqachon bor (eski agent yetkazgan edi) — deterministik Id.
        _server.Events.Add(new AttendanceEventDto(AgentAttendance.EventId(FakeTerminal.Serial, 1), Olim, AttendanceType.In, At(8).AddDays(-2), AgentAttendance.DeviceId(FakeTerminal.Serial)));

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
        (await _store.GetUnsentEventsAsync(10)).Should().BeEmpty();
        _server.Events.Should().HaveCount(2, "takror yozilmadi");
        (await Cursor()).Should().Be(2);
        log.Should().Contain("Terminaldan dastlabki import: 2 voqea (30 kun)");

        // Terminalda voqea yo'q holatda ham dastlabki import bir marta: kursor 0 qolsa ham keyingi poll oddiy oynada.
        _clock.Now += TimeSpan.FromSeconds(10);
        await bridge.TickAsync();
        _terminal.EventQueriesFrom[^1].Should().Be(_clock.Now - bridge.Options.EventsLookBack);
    }

    // ---------- Bosqich 8 §0.3: «Dastlabki import: N kun» ----------

    [Fact]
    public async Task Initial_import_depth_comes_from_the_setting()
    {
        await _store.UpdateStateAsync(s => s.InitialLookBackDays = 7);
        var log = new List<string>();
        using var bridge = Bridge(log: log);
        _clock.Now = At(18);
        _terminal.Events.Add((1, "1", At(8).AddDays(-1), null));

        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        _terminal.EventQueriesFrom.Should().ContainSingle().Which.Should().Be(_clock.Now - TimeSpan.FromDays(7), "faqat 7 kun");
        log.Should().Contain("Terminaldan dastlabki import: 1 voqea (7 kun)");
    }

    [Fact]
    public async Task Initial_import_zero_days_sets_cursor_to_current_serial_and_imports_nothing()
    {
        await _store.UpdateStateAsync(s => s.InitialLookBackDays = 0);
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
        log.Should().Contain("Dastlabki import o'tkazib yuborildi: kursor 3");
        log.Should().NotContain(l => l.StartsWith("Terminaldan dastlabki import:"));
        _server.Events.Should().BeEmpty();

        // Keyingi voqea — oddiy yo'lda yoziladi; eski 1–3 hech qachon olinmaydi.
        _terminal.Events.Add((4, "1", At(17, 30), null));
        _clock.Now += TimeSpan.FromSeconds(10);
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(1);
        _server.Events.Should().ContainSingle().Which.OccurredAt.Should().Be(At(17, 30));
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
        tick.EventsAdded.Should().Be(0, "voqealar ham kutadi — aks holda noma'lum tabel deb kursor bilan yo'qolardi");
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
        log.Should().Contain("Terminaldan dastlabki import: 1 voqea (30 kun)");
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
        log.Should().Contain("Terminaldan serverga 2 yuz ko'chirildi");
        var employees = await _store.GetEmployeesAsync();
        employees.Single(e => e.Id == Olim).FaceWrittenAt.Should().Be(_clock.Now, "server bergan UpdatedAt");
        employees.Single(e => e.Id == Olim).NeedsFaceWrite.Should().BeFalse();
        employees.Single(e => e.Id == Sanjar).FaceWrittenAt.Should().BeNull();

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
        (await _store.GetEmployeesAsync()).Single(e => e.Id == Olim).FaceWrittenAt.Should().Be(_clock.Now.AddDays(-1));

        // Desktop serverdagi yuzni yangiladi (UploadFace buyrug'i) → odatdagidek terminalga ketadi.
        _server.Faces[Olim] = new EmployeeFaceDto(Olim, Convert.ToBase64String(newerJpeg), _clock.Now.AddMinutes(1));
        var upload = Cmd(TerminalCommandType.UploadFace, Olim, Convert.ToBase64String(newerJpeg));
        _server.Pending.Add(upload);
        _clock.Now += TimeSpan.FromMinutes(2);
        (await bridge.TickAsync()).CommandsRun.Should().Be(1);
        _server.Results[upload.Id].Error.Should().BeNull();
        _terminal.Faces["1"].Should().Equal(newerJpeg);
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
        third.State.InitialLookBackDays.Should().Be(0);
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

    private sealed class FakeServer : IAgentServer
    {
        public bool Down { get; set; }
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

        public bool Online { get; set; } = true;
        public Dictionary<string, (string Name, bool Enabled)> Users { get; } = [];
        public HashSet<string> FacedUsers { get; } = [];
        public Dictionary<string, byte[]> Faces { get; } = [];
        public List<(long Serial, string EmployeeNo, DateTimeOffset Time, string? Status)> Events { get; } = [];
        /// <summary>Oxirgi AcsEvent so'rovining startTime — qancha orqadan so'ralgani (dastlabki import tekshiruvi).</summary>
        public List<DateTimeOffset> EventQueriesFrom { get; } = [];
        public string? AttendanceMode { get; private set; }
        public byte[] CaptureJpeg { get; set; } = [0xFF, 0xD8];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!Online)
                throw new HttpRequestException("unreachable");
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path.EndsWith("/ISAPI/System/deviceInfo", StringComparison.Ordinal))
                return Text($"<DeviceInfo><model>DS-TEST</model><serialNumber>{Serial}</serialNumber><firmwareVersion>V1</firmwareVersion><deviceName>T</deviceName></DeviceInfo>", "application/xml");
            if (path.EndsWith("/ISAPI/AccessControl/AcsEvent", StringComparison.Ordinal))
            {
                using (var q = JsonDocument.Parse(body))
                    EventQueriesFrom.Add(DateTimeOffset.Parse(q.RootElement.GetProperty("AcsEventCond").GetProperty("startTime").GetString()!, System.Globalization.CultureInfo.InvariantCulture));
                var list = Events.Select(e => new Dictionary<string, object?>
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
                var all = Users.Select(u => new { employeeNo = u.Key, name = u.Value.Name, Valid = new { enable = u.Value.Enabled }, numOfFace = Faces.ContainsKey(u.Key) || FacedUsers.Contains(u.Key) ? 1 : 0 }).ToList();
                return Text(JsonSerializer.Serialize(new { UserInfoSearch = new { numOfMatches = all.Count, responseStatusStrg = "OK", UserInfo = all } }), "application/json");
            }
            if (path.EndsWith("/ISAPI/AccessControl/UserInfo/Record", StringComparison.Ordinal) || path.EndsWith("/ISAPI/AccessControl/UserInfo/Modify", StringComparison.Ordinal))
            {
                using var q = JsonDocument.Parse(body);
                var u = q.RootElement.GetProperty("UserInfo");
                Users[u.GetProperty("employeeNo").GetString()!] = (u.GetProperty("name").GetString()!, u.GetProperty("Valid").GetProperty("enable").GetBoolean());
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
