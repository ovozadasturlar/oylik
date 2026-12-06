using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Oylik.Contracts;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;

namespace Oylik.Server.Tests;

/// <summary>
/// Bosqich 5 (zanjir): agentning o'z «Sozlamalar» oynasi mantig'i (<see cref="AgentSettingsModel"/>, agent.db) — haqiqiy server
/// (TestServer, SQLite) bilan JOIN (Kind=Agent) va soxta terminal bilan tekshirish/saqlash; saqlangach agent sikli
/// (<see cref="AgentBridge"/>) yangi sozlama bilan haqiqiy server endpointlariga chiqadi.
/// </summary>
public sealed class AgentSettingsTests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-agent-settings-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHikTerminal _terminal = new();
    private HttpClient _http = null!;
    private AgentStore _store = null!;

    public async Task InitializeAsync()
    {
        _http = _server.CreateClient();
        Directory.CreateDirectory(_home);
        _store = new AgentStore(new AppPaths(_home));
        await _store.OpenAsync();
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        _server.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private HikTerminalClient TerminalClient(string url, string pass) => new(url, "admin", pass, new HttpClient(_terminal));

    private AgentSettingsModel Model(List<string>? log = null) => new(_store, _server.Clock, serverHttp: _ => _http,
        terminalClientFactory: TerminalClient, log: log is null ? null : log.Add);

    private AgentBridge Bridge() => new(_store, _server.Clock, serverHttp: _ => _http,
        terminalFactory: TerminalClient, discover: (_, _, _) => Task.FromResult<string?>(null),
        realtime: new RealtimeChannel(_ => _server.Server.CreateHandler(), Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling));

    private async Task<string> JoinCodeAsync(HttpClient main, Guid installationId)
    {
        var res = await (await _server.AdminAsync(main)).PostAsJsonAsync(Api.Routes.JoinCodes(installationId), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
    }

    [Fact]
    public async Task Join_validates_inputs_before_contacting_the_server()
    {
        var model = Model();
        var s = await model.LoadAsync();
        s.ServerConfigured.Should().BeFalse();
        s.ApiKeyUnreadable.Should().BeFalse();
        s.Employees.Should().Be(0);

        (await model.JoinAsync(null, "", Guid.NewGuid().ToString(), "123456")).Outcome.Should().Be(AgentJoinOutcome.UrlRequired);
        (await model.JoinAsync("bu manzil emas", null, Guid.NewGuid().ToString(), "123456")).Outcome.Should().Be(AgentJoinOutcome.UrlInvalid);
        (await model.JoinAsync(null, "http://127.0.0.1:9", "bu-id-emas", "123456")).Outcome.Should().Be(AgentJoinOutcome.InstallationIdInvalid);
        (await model.JoinAsync(null, "http://127.0.0.1:9", Guid.Empty.ToString(), "123456")).Outcome.Should().Be(AgentJoinOutcome.InstallationIdInvalid);
        (await model.JoinAsync(null, "http://127.0.0.1:9", Guid.NewGuid().ToString(), "  ")).Outcome.Should().Be(AgentJoinOutcome.CodeRequired);
        _store.Secrets.ServerApiKey.Should().BeNull("hech narsa saqlanmadi");
        _store.Config.Server.GlobalUrl.Should().BeNull();
    }

    [Fact]
    public async Task Join_as_agent_saves_key_and_bridge_talks_to_the_real_server()
    {
        var (main, installationId) = await _server.RegisterAsync();
        await TestServer.PutEmployeesAsync(main, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var url = _http.BaseAddress!.ToString();
        var log = new List<string>();
        var saved = 0;
        var model = Model(log);
        model.Saved += () => saved++;
        await model.LoadAsync();

        (await model.JoinAsync(null, url, installationId.ToString(), "000000")).Outcome.Should().Be(AgentJoinOutcome.CodeWrong);
        saved.Should().Be(0);

        var code = await JoinCodeAsync(main, installationId);
        var r = await model.JoinAsync(null, url, installationId.ToString(), code);
        r.Ok.Should().BeTrue(r.Error);
        saved.Should().Be(1);
        log.Should().Contain(l => l.Contains("agent sifatida ulandi"));
        var s = model.Current!;
        s.ServerConfigured.Should().BeTrue();
        s.ApiKeyUnreadable.Should().BeFalse();
        s.InstallationId.Should().Be(installationId);
        s.GlobalServerUrl.Should().Be(url.TrimEnd('/'));
        if (OperatingSystem.IsWindows())
            File.ReadAllText(_store.Secrets.Path).Should().Contain("dpapi-m:", "agent.secrets — DPAPI LocalMachine");
        (await model.JoinAsync(null, url, installationId.ToString(), code)).Outcome.Should().Be(AgentJoinOutcome.CodeUsed);

        // Terminal sozlandi → agent sikli: xodimlar serverdan → terminalga; holat serverga (AgentId qaytadi).
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        using var bridge = Bridge();
        var tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
        tick.EmployeesPulled.Should().Be(1);
        tick.EmployeesWritten.Should().Be(1);
        _terminal.Users["1"].Name.Should().Be("Олим ака");
        tick.StatusReported.Should().BeTrue();
        _store.State.AgentId.Should().NotBeNull("server holat javobida agent Id beradi");
        bridge.Status.ServerConfigured.Should().BeTrue();
        bridge.Status.Health.Should().Be(AgentHealth.Ok);

        // Desktop terminal holatini serverdan ko'radi.
        var mainKey = main.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).First();
        var statuses = await new ServerClient(url, mainKey, await _server.AdminHttpAsync(mainKey)).GetTerminalStatusAsync();
        statuses.Should().ContainSingle().Which.Online.Should().BeTrue();

        // Terminal voqeasi → server (agent kalit bilan events POST).
        _terminal.Events.Add((7, "1", _server.Clock.GetUtcNow().AddMinutes(-10)));
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(1);
        var events = await main.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=10", Api.Json);
        events!.Events.Should().ContainSingle().Which.Type.Should().Be(AttendanceType.In);
    }

    [Fact]
    public async Task Save_server_urls_without_rejoin_keeps_key_and_moves_the_bridge()
    {
        var model = Model();
        await model.LoadAsync();
        // Hali JOIN qilinmagan — manzil saqlanmaydi (oynada tugma o'chiq, model ham rad etadi).
        (await model.SaveServerUrlsAsync(null, "http://127.0.0.1:9")).Outcome.Should().Be(AgentUrlsOutcome.NotJoined);
        _store.Config.Server.GlobalUrl.Should().BeNull();

        var (main, installationId) = await _server.RegisterAsync();
        await TestServer.PutEmployeesAsync(main, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var url = _http.BaseAddress!.ToString().TrimEnd('/');
        var code = await JoinCodeAsync(main, installationId);
        (await model.JoinAsync(null, url, installationId.ToString(), code)).Ok.Should().BeTrue();
        var key = _store.Secrets.ServerApiKey;
        var saved = 0;
        model.Saved += () => saved++;

        (await model.SaveServerUrlsAsync("", "  ")).Outcome.Should().Be(AgentUrlsOutcome.UrlRequired);
        (await model.SaveServerUrlsAsync("bu manzil emas", null)).Outcome.Should().Be(AgentUrlsOutcome.UrlInvalid);
        saved.Should().Be(0);
        _store.Config.Server.GlobalUrl.Should().Be(url);

        // Manzil bo'yicha yo'naltirish: «dead» — javob bermaydi; qolgan hamma manzil — o'sha test server (so'rovlar sanaladi).
        var counting = new CountingHandler(_server.Server.CreateHandler());
        var routedHttp = new HttpClient(counting);
        var dead = new HttpClient(new DeadHandler());
        Func<string, HttpClient?> route = u => u.Contains("dead", StringComparison.Ordinal) ? dead : routedHttp;
        var log = new List<string>();
        var routed = new AgentSettingsModel(_store, _server.Clock, serverHttp: route, log: log.Add);
        routed.Saved += () => saved++;

        // Yangi manzil javob bermasa — saqlanmaydi (xato manzil agentni oflayn qilib qo'ymasin).
        var r = await routed.SaveServerUrlsAsync(null, "http://dead.example:9");
        r.Outcome.Should().Be(AgentUrlsOutcome.Unreachable);
        r.Error.Should().NotBeNullOrEmpty();
        saved.Should().Be(0);
        _store.Config.Server.GlobalUrl.Should().Be(url);

        // Yangi manzil (lokal) mavjud kalit bilan javob beradi → faqat manzillar yangilanadi; kalit/ID/kursor o'sha.
        var synced = _store.State.EmployeesSyncedAt;
        r = await routed.SaveServerUrlsAsync("http://192.0.2.5:5000/", "https://oylik.example.uz");
        r.Ok.Should().BeTrue(r.Error);
        saved.Should().Be(1);
        counting.Requests.Should().BeGreaterThan(0, "yangi manzil kalit bilan tekshirildi");
        log.Should().Contain(l => l.Contains("manzillari yangilandi"));
        _store.Config.Server.LocalUrl.Should().Be("http://192.0.2.5:5000");
        _store.Config.Server.GlobalUrl.Should().Be("https://oylik.example.uz");
        _store.Secrets.ServerApiKey.Should().Be(key, "kalit o'zgarmaydi");
        _store.State.InstallationId.Should().Be(installationId);
        _store.State.EmployeesSyncedAt.Should().Be(synced);
        routed.Current!.LocalServerUrl.Should().Be("http://192.0.2.5:5000");
        routed.Current.ServerConfigured.Should().BeTrue();

        // O'sha manzillar qayta saqlansa — bazaga yozilmaydi, lekin Saved chaqiriladi (oyna yangilansin).
        (await routed.SaveServerUrlsAsync("http://192.0.2.5:5000", "https://oylik.example.uz")).Ok.Should().BeTrue();
        saved.Should().Be(2);

        // Agent sikli yangi manzil bilan ishlaydi: ulanish manzil bo'yicha qayta quriladi, server so'rovlari yangi manzilga ketadi.
        using var bridge = new AgentBridge(_store, _server.Clock, serverHttp: route,
            terminalFactory: TerminalClient, discover: (_, _, _) => Task.FromResult<string?>(null),
            realtime: new RealtimeChannel(_ => _server.Server.CreateHandler(), Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling));
        var before = counting.Requests;
        var tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.EmployeesPulled.Should().Be(1);
        counting.Requests.Should().BeGreaterThan(before, "so'rovlar yangi (lokal) manzil orqali");
        counting.Hosts.Should().Contain("192.0.2.5").And.NotContain("dead.example");

        // Manzil yana o'zgardi (sikl ishlab turganda) — keyingi tick yangi ulanish bilan.
        (await routed.SaveServerUrlsAsync("http://192.0.2.6:5000", null)).Ok.Should().BeTrue();
        counting.Hosts.Clear();
        (await bridge.TickAsync()).ServerError.Should().BeNull();
        counting.Hosts.Should().Contain("192.0.2.6").And.NotContain("192.0.2.5");
    }

    /// <summary>
    /// Bosqich 8 §0.1 (05.12 hodisasi): agent boshqa Kompyuter ID ga qayta ulansa — eski o'rnatma xodimlari keshda qolib «takroriy
    /// tabel» bo'lmasin: kesh (yozuv/yuz belgilari bilan) tozalanadi, terminal kursori saqlanadi (eski voqealar qayta import
    /// qilinmaydi). O'sha Kompyuter ID ga qayta ulanish — hech narsa tozalanmaydi. Xodimsiz o'rnatma — Sozlamalarda ogohlantirish.
    /// </summary>
    [Fact]
    public async Task Rejoin_to_another_installation_clears_employee_cache_but_keeps_terminal_cursor()
    {
        var (mainA, installationA) = await _server.RegisterAsync("Zavod A");
        await TestServer.PutEmployeesAsync(mainA, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var (mainB, installationB) = await _server.RegisterAsync("Zavod B");
        var url = _http.BaseAddress!.ToString();
        var log = new List<string>();
        var model = Model(log);
        await model.LoadAsync();

        (await model.JoinAsync(null, url, installationA.ToString(), await JoinCodeAsync(mainA, installationA))).Ok.Should().BeTrue();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        _terminal.Events.Add((7, "1", _server.Clock.GetUtcNow().AddMinutes(-10)));
        using (var bridge = Bridge())
        {
            var tick = await bridge.TickAsync();
            tick.ServerError.Should().BeNull();
            tick.EmployeesWritten.Should().Be(1);
            tick.EventsSent.Should().Be(1);
        }
        (await _store.GetEmployeesAsync()).Should().ContainSingle("A xodimi keshda");
        (await _store.GetTerminalMarksAsync(FakeHikTerminal.Serial)).Values.Should().ContainSingle(m => m.WrittenSignature != null, "terminalga yozilgan (terminal bo'yicha belgi)");
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(7);
        (await model.LoadAsync()).NeedsImportConfirmation.Should().BeFalse("A da xodim bor");
        // Outbox'da hali jo'natilmagan voqea (server oflayn paytida yozilgan deylik) — A xodimi Id'si bilan.
        var olimId = (await _store.GetEmployeesAsync()).Single().Id;
        var now = _server.Clock.GetUtcNow();
        await _store.AddTapsAsync([new AgentTap { TerminalSerial = FakeHikTerminal.Serial, SerialNo = 8, OccurredAt = now, EmployeeNo = "1", CreatedAt = now }], FakeHikTerminal.Serial, 8);
        (await _store.GetUnsentTapsAsync(10)).Should().ContainSingle();

        // O'sha o'rnatmaga qayta ulanish (yangi kod) — kesh, outbox va kursor tegilmaydi.
        (await model.JoinAsync(null, url, installationA.ToString(), await JoinCodeAsync(mainA, installationA))).Ok.Should().BeTrue();
        (await _store.GetEmployeesAsync()).Should().ContainSingle();
        (await _store.GetUnsentTapsAsync(10)).Should().ContainSingle("jo'natilmagan tanish qoladi — o'sha o'rnatma");
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(8);
        log.Should().NotContain(l => l.Contains("keshi tozalandi"));

        // Boshqa o'rnatma (B, xodimsiz) — kesh tozalanadi, kursor qoladi.
        (await model.JoinAsync(null, url, installationB.ToString(), await JoinCodeAsync(mainB, installationB))).Ok.Should().BeTrue();
        _store.State.InstallationId.Should().Be(installationB);
        (await _store.GetEmployeesAsync()).Should().BeEmpty("A xodimlari B da «takroriy tabel» bo'lmasin");
        (await _store.GetUnsentTapsAsync(10)).Should().BeEmpty("A tabelli tanish B serveriga ketmaydi (boshqa odam bo'lishi mumkin)");
        (await _store.CountAcceptedTapsSinceAsync(DateTimeOffset.MinValue)).Should().Be(1, "yetkazilgan tanish (tarix) qoladi");
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(8, "eski voqealar qayta import qilinmaydi");
        _store.State.ImportConfirmed.Should().BeFalse();
        log.Should().ContainSingle(l => l.Contains("keshi tozalandi") && l.Contains("1 jo'natilmagan tanish tashlandi"));

        // B da xodim 0 → sikl xodimlarni tortadi (0), terminal importi kutadi; Sozlamalar ogohlantiradi.
        _terminal.Users["1"] = ("Олим ака", true);
        using (var bridge = Bridge())
        {
            var tick = await bridge.TickAsync();
            // Qurilmalar o'rnatma bo'yicha (df6dba2): o'sha terminal (DeviceId = hik-terminal:{seriya}) A dan B ga o'tsa v2 status 204, B da o'z qatori.
            tick.ServerError.Should().BeNull();
            tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
            tick.Import.Should().BeNull("«Davom et» kutilmoqda");
            var deviceId = AgentAttendance.DeviceId(FakeHikTerminal.Serial);
            (await (await _server.AdminAsync(mainB)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Should().Contain(d => d.Id == deviceId, "terminal qurilmasi B da");
            (await (await _server.AdminAsync(mainA)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!.Should().Contain(d => d.Id == deviceId, "A dagi qatori ham qoladi (tarix)");

            // «Davom et» → B ga terminal xodimi import, tanish B da Accepted (A dagi 7 bilan to'qnashmaydi — boshqa o'rnatma).
            await model.ConfirmImportAsync();
            _terminal.Events.Add((9, "1", _server.Clock.GetUtcNow().AddMinutes(-1)));
            _server.Clock.Advance(TimeSpan.FromSeconds(10));
            tick = await bridge.TickAsync();
            tick.ServerError.Should().BeNull();
            tick.Import!.Added.Should().Be(1, "terminaldagi 1-tabel B ga xodim sifatida");
            tick.EventsSent.Should().Be(1, "B da taps Accepted");
            (await mainB.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=10", Api.Json))!.Events
                .Should().ContainSingle().Which.DeviceId.Should().Be(deviceId);
            (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(9);
        }
        (await model.LoadAsync()).NeedsImportConfirmation.Should().BeFalse("«Davom et» bosildi");
        (await mainB.GetFromJsonAsync<List<EmployeeDto>>(Api.Routes.Employees, Api.Json))!.Should().ContainSingle(e => e.TabelNo == "1", "tasdiqdan keyin import");
    }

    [Fact]
    public async Task Join_reports_unreachable_server()
    {
        var model = new AgentSettingsModel(_store, _server.Clock, serverHttp: _ => new HttpClient(new DeadHandler()));
        var r = await model.JoinAsync("http://192.0.2.1:9", null, Guid.NewGuid().ToString(), "123456");
        r.Outcome.Should().Be(AgentJoinOutcome.Unreachable);
        r.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Terminal_test_and_save_store_protected_password_and_mode()
    {
        var model = Model();
        var s = await model.LoadAsync();
        s.TerminalHasPassword.Should().BeFalse();

        (await model.TestTerminalAsync("", "pass")).Outcome.Should().Be(AgentTerminalOutcome.UrlRequired);
        (await model.TestTerminalAsync("192.0.2.10", "")).Outcome.Should().Be(AgentTerminalOutcome.PasswordRequired, "bazada ham parol yo'q");
        _terminal.Online = false;
        (await model.TestTerminalAsync("192.0.2.10", "pass")).Outcome.Should().Be(AgentTerminalOutcome.Failed);
        _terminal.Online = true;

        var test = await model.TestTerminalAsync("192.0.2.10", "pass");
        test.Ok.Should().BeTrue(test.Error);
        test.Info!.Model.Should().Be("DS-TEST");

        _terminal.Events.Add((41, "1", _server.Clock.GetUtcNow().AddHours(-2)));
        var saved = 0;
        model.Saved += () => saved++;
        var r = await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: true);
        r.Ok.Should().BeTrue(r.Error);
        saved.Should().Be(1);
        _terminal.AttendanceMode.Should().Be("manual", "tasdiq rejimi terminalga yozildi");
        _terminal.KeysWritten.Should().Be(6);

        var now = model.Current!;
        now.TerminalUrl.Should().Be("http://192.0.2.10");
        now.TerminalHasPassword.Should().BeTrue();
        now.TerminalEnabled.Should().BeTrue();
        now.TerminalRequireConfirm.Should().BeTrue();
        _store.Secrets.GetTerminalPassword(FakeHikTerminal.Serial).Should().Be("pass", "parol agent.secrets da, kalit — seriya");
        File.ReadAllText(_store.ConfigFile.Path).Should().NotContain("\"pass\"", "agent.json da parol turmaydi");
        _store.Config.Terminals.Single().Serial.Should().Be(FakeHikTerminal.Serial);
        _store.Config.Terminals.Single().Mode.Should().Be(TerminalMode.Button, "tasdiq → button");
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(0, "kursorga tegilmaydi — tarixni agent sikli import qiladi (tiklash)");

        // Parol bo'sh (o'zgarmadi) — saqlangani qoladi; terminal o'chiq — terminalga murojaat yo'q.
        var before = _terminal.Requests;
        (await model.SaveTerminalAsync("192.0.2.10", null, enabled: false, requireConfirm: false)).Ok.Should().BeTrue();
        _terminal.Requests.Should().Be(before);
        model.Current!.TerminalEnabled.Should().BeFalse();
        model.Current.TerminalHasPassword.Should().BeTrue();

        // Agent sikli (bitta AgentStore) yangi sozlamani oladi: o'chiq → terminal so'ralmaydi; yoqilsa — ulanadi.
        using var bridge = Bridge();
        (await bridge.TickAsync()).TerminalConnected.Should().BeFalse();
        _terminal.Requests.Should().Be(before);
        (await model.SaveTerminalAsync("192.0.2.10", null, enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        _terminal.AttendanceMode.Should().Be("disable");
        var tick = await bridge.TickAsync();
        tick.TerminalConnected.Should().BeTrue();
        tick.EventsAdded.Should().Be(0, "server ulanmagan — dastlabki import (tarix) keyinga qoldiriladi");
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(0);
    }

    /// <summary>So'rovlarni sanaydi va qaysi hostga ketganini eslab qoladi — manzil almashuvi tekshiruvi uchun.</summary>
    private sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Requests { get; private set; }
        public HashSet<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Hosts.Add(request.RequestUri!.Host);
            return base.SendAsync(request, ct);
        }
    }

    private sealed class DeadHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("unreachable");
    }
}
