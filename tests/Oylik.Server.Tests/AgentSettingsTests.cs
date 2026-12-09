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
    public async Task Rejoin_to_another_installation_keeps_cursors_sends_pending_taps_and_reads_from_the_next_serial()
    {
        // B4 (G1): agent A da, ma'lumot B da — B ga o'tish: kursor 1000 saqlanadi (keyingi o'qish 1001 dan), jo'natilmagan tanish B ga
        // ketadi, A ga yetkazilgan qayta yuborilmaydi, xodim keshi B dan, Epoch +1; o'tish tasdiq bilan (ogohlantirish).
        var (mainA, installationA) = await _server.RegisterAsync("Zavod A");
        await TestServer.PutEmployeesAsync(mainA, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var (mainB, installationB) = await _server.RegisterAsync("Zavod B");
        await TestServer.PutEmployeesAsync(mainB, TestServer.Employee("Олим ака") with { TabelNo = "1" }, TestServer.Employee("Санжар") with { TabelNo = "2" });
        var url = _http.BaseAddress!.ToString();
        var log = new List<string>();
        var model = Model(log);
        await model.LoadAsync();

        (await model.JoinAsync(null, url, installationA.ToString(), await JoinCodeAsync(mainA, installationA))).Ok.Should().BeTrue();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        var now = _server.Clock.GetUtcNow();
        _terminal.Events.Add((999, "1", now.AddHours(-4)));
        using (var bridge = Bridge())
        {
            var tick = await bridge.TickAsync();
            tick.ServerError.Should().BeNull();
            tick.EmployeesWritten.Should().Be(1);
            tick.EventsSent.Should().Be(1, "999 — A ga yetkazildi");
        }
        // 1000 terminaldan o'qilgan, lekin server javob bermay qolgan (outbox'da) — kursor 1000.
        _terminal.Events.Add((1000, "1", now.AddHours(-3)));
        await _store.AddTapsAsync([new AgentTap { TerminalSerial = FakeHikTerminal.Serial, SerialNo = 1000, OccurredAt = now.AddHours(-3), EmployeeNo = "1", CreatedAt = now }],
            FakeHikTerminal.Serial, 1000);
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(1000);

        // O'sha o'rnatmaga qayta ulanish — tekshiruvsiz, hech narsa tozalanmaydi.
        var same = await model.JoinAsync(null, url, installationA.ToString(), await JoinCodeAsync(mainA, installationA));
        same.Outcome.Should().Be(AgentJoinOutcome.Joined);
        same.Check.Should().BeNull("o'sha o'rnatma");
        (await _store.GetEmployeesAsync()).Should().ContainSingle();
        (await _store.GetUnsentTapsAsync(10)).Should().ContainSingle();

        // B: avval tekshiruv va tasdiq — hali hech narsa o'zgarmagan.
        var r = await model.JoinAsync(null, url, installationB.ToString(), await JoinCodeAsync(mainB, installationB));
        r.Outcome.Should().Be(AgentJoinOutcome.NeedsConfirmation);
        r.Check.Should().BeEquivalentTo(new AgentJoinCheck(installationB, SwitchingInstallation: true, Employees: 2, Terminals: 1, TerminalUsers: 1, [], []));
        model.PendingJoinCheck.Should().Be(r.Check);
        _store.State.InstallationId.Should().Be(installationA, "tasdiqsiz o'tilmaydi");
        (await _store.GetEmployeesAsync()).Should().ContainSingle();

        r = await model.ConfirmJoinAsync();
        r.Ok.Should().BeTrue(r.Error);
        _store.State.InstallationId.Should().Be(installationB);
        (await _store.GetEmployeesAsync()).Should().BeEmpty("A keshi tozalandi — B dan qayta olinadi");
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(1000, "eski voqealar qayta o'qilmaydi");
        (await _store.GetCursorRowAsync(FakeHikTerminal.Serial))!.Epoch.Should().Be(1, "o'tish — epoch +1");
        (await _store.GetUnsentTapsAsync(10)).Should().ContainSingle(t => t.SerialNo == 1000, "jo'natilmagan tanish B ga ketadi");
        log.Should().ContainSingle(l => l.StartsWith("Boshqa o'rnatmaga o'tildi") && l.Contains("1 jo'natilmagan tanish yangi o'rnatmaga yuboriladi"));

        // Keyingi o'qish 1001 dan: 1001 va 1002 yangi, 1000 (outbox) bilan B ga 3 ta; A ga hech narsa qayta ketmaydi.
        _terminal.Events.Add((1001, "1", now.AddHours(-2)));
        _terminal.Events.Add((1002, "1", now.AddHours(-1)));
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        using (var bridge = Bridge())
        {
            var tick = await bridge.TickAsync();
            tick.ServerError.Should().BeNull();
            tick.TerminalConnected.Should().BeTrue(tick.TerminalError);
            tick.EventsAdded.Should().Be(2, "faqat 1001 va 1002 — kursordan keyingilar");
            tick.EventsSent.Should().Be(3, "outbox'dagi 1000 + yangi ikkitasi");
        }
        (await _store.GetCursorAsync(FakeHikTerminal.Serial)).Should().Be(1002);
        (await mainB.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=10", Api.Json))!.Events
            .Select(e => e.OccurredAt).Should().BeEquivalentTo([now.AddHours(-3), now.AddHours(-2), now.AddHours(-1)]);
        (await mainA.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=10", Api.Json))!.Events
            .Should().ContainSingle("A da faqat 999 — qayta yuborilmadi").Which.OccurredAt.Should().Be(now.AddHours(-4));
    }

    [Fact]
    public async Task Join_check_stops_when_the_new_installation_has_no_employees()
    {
        // B4 (G3, deploy-oldin-holat qoidasi): terminalda foydalanuvchi bor, o'rnatma bo'sh — ulanish to'xtatiladi, hech narsa saqlanmaydi.
        var (mainA, installationA) = await _server.RegisterAsync("Zavod A");
        await TestServer.PutEmployeesAsync(mainA, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var (mainEmpty, installationEmpty) = await _server.RegisterAsync("Bo'sh");
        var url = _http.BaseAddress!.ToString();
        var log = new List<string>();
        var model = Model(log);
        await model.LoadAsync();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        _terminal.Users["1"] = ("Олим ака", true);

        // Yangi agent (agent.db yangidan) terminali bilan bo'sh o'rnatmaga — to'xtaydi.
        var r = await model.JoinAsync(null, url, installationEmpty.ToString(), await JoinCodeAsync(mainEmpty, installationEmpty));
        r.Outcome.Should().Be(AgentJoinOutcome.TargetEmpty);
        r.Check!.Should().Match<AgentJoinCheck>(c => c.Blocked && c.Employees == 0 && c.TerminalUsers == 1 && !c.SwitchingInstallation);
        _store.State.InstallationId.Should().BeNull("hech narsa saqlanmadi");
        _store.ServerConfigured.Should().BeFalse();
        model.PendingJoinCheck.Should().BeNull("bo'sh o'rnatmani tasdiqlab bo'lmaydi");
        log.Should().Contain(l => l.StartsWith("Ulanishdan oldingi tekshiruv") && l.Contains("0 faol xodim") && l.Contains("1 foydalanuvchi"));
        log.Should().Contain(l => l.StartsWith("Ulanish to'xtatildi"));

        // A — xodim bor, ism mos: tasdiqsiz ulanadi (birinchi ulanish).
        var joined = await model.JoinAsync(null, url, installationA.ToString(), await JoinCodeAsync(mainA, installationA));
        joined.Outcome.Should().Be(AgentJoinOutcome.Joined, joined.Error);
        joined.Check!.Mismatches.Should().BeEmpty();
        var keyA = _store.Secrets.ServerApiKey;

        // A dan bo'sh o'rnatmaga o'tishga urinish ham to'xtaydi — A sozlamasi va kaliti joyida.
        r = await model.JoinAsync(null, url, installationEmpty.ToString(), await JoinCodeAsync(mainEmpty, installationEmpty));
        r.Outcome.Should().Be(AgentJoinOutcome.TargetEmpty);
        r.Check!.SwitchingInstallation.Should().BeTrue();
        _store.State.InstallationId.Should().Be(installationA);
        _store.Secrets.ServerApiKey.Should().Be(keyA);
    }

    [Fact]
    public async Task Join_check_lists_tabel_and_name_mismatches_and_applies_only_after_confirmation()
    {
        // B4 (G3): terminal foydalanuvchilari ↔ yangi o'rnatma (tabel + ism): ism boshqa / tabel yo'q — ro'yxat, ulanish faqat tasdiq bilan.
        var (mainA, installationA) = await _server.RegisterAsync("Zavod A");
        await TestServer.PutEmployeesAsync(mainA, TestServer.Employee("Олим ака") with { TabelNo = "1" }, TestServer.Employee("Санжар") with { TabelNo = "2" });
        var (mainB, installationB) = await _server.RegisterAsync("Zavod B");
        await TestServer.PutEmployeesAsync(mainB, TestServer.Employee("Олим Каримов") with { TabelNo = "1" }, TestServer.Employee("Ботир") with { TabelNo = "3" });
        var url = _http.BaseAddress!.ToString();
        var log = new List<string>();
        var model = Model(log);
        await model.LoadAsync();
        (await model.JoinAsync(null, url, installationA.ToString(), await JoinCodeAsync(mainA, installationA))).Ok.Should().BeTrue();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        _terminal.Users["1"] = ("Олим ака", true);
        _terminal.Users["0002"] = ("Санжар", true); // tabel kaliti boshidagi nollarsiz

        var r = await model.JoinAsync(null, url, installationB.ToString(), await JoinCodeAsync(mainB, installationB));
        r.Outcome.Should().Be(AgentJoinOutcome.NeedsConfirmation);
        r.Check!.Employees.Should().Be(2);
        r.Check.TerminalUsers.Should().Be(2);
        r.Check.Mismatches.Should().Equal(new AgentJoinMismatch("1", "Олим ака", "Олим Каримов"), new AgentJoinMismatch("2", "Санжар", null));
        log.Should().Contain(l => l.Contains("tabel 1: terminalda «Олим ака», o'rnatmada «Олим Каримов»") && l.Contains("tabel 2 («Санжар») o'rnatmada yo'q"));

        // «Yo'q» — hech narsa o'zgarmaydi, kutayotgan ulanish tashlanadi.
        model.CancelJoin();
        model.PendingJoinCheck.Should().BeNull();
        _store.State.InstallationId.Should().Be(installationA);
        log.Should().Contain(l => l.StartsWith("Ulanish bekor qilindi"));
        await FluentActions.Awaiting(() => model.ConfirmJoinAsync()).Should().ThrowAsync<InvalidOperationException>();

        // Yangi kod bilan qayta — «Ha» → B.
        r = await model.JoinAsync(null, url, installationB.ToString(), await JoinCodeAsync(mainB, installationB));
        r.Outcome.Should().Be(AgentJoinOutcome.NeedsConfirmation);
        r = await model.ConfirmJoinAsync();
        r.Ok.Should().BeTrue(r.Error);
        r.Check!.Mismatches.Should().HaveCount(2);
        _store.State.InstallationId.Should().Be(installationB);
        log.Should().Contain("Ulanish tekshiruvi foydalanuvchi tomonidan tasdiqlandi");
    }

    [Fact]
    public async Task Join_with_a_desktop_code_reports_kind_mismatch_and_keeps_the_code()
    {
        // B4 (G4): kod turi yaratuvchidan — desktop kodi bilan agent ulanmaydi (400 JOIN_KIND_MISMATCH), kod ishlatilmaydi.
        var (main, installationId) = await _server.RegisterAsync();
        var res = await (await _server.AdminAsync(main)).PostAsJsonAsync(Api.Routes.JoinCodes(installationId), new CreateJoinCodeRequest(ClientKind.Desktop), Api.Json);
        res.EnsureSuccessStatusCode();
        var code = (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var log = new List<string>();
        var model = Model(log);

        var r = await model.JoinAsync(null, _http.BaseAddress!.ToString(), installationId.ToString(), code);
        r.Outcome.Should().Be(AgentJoinOutcome.KindMismatch);
        r.Error.Should().Contain("kompyuter uchun");
        _store.ServerConfigured.Should().BeFalse();
        log.Should().ContainSingle(l => l.StartsWith("Ulanish kodi agent uchun emas"));
        var desktop = await new ServerClient(_http.BaseAddress!.ToString(), null, _server.CreateClient()).JoinAsync(installationId, code, "Desktop 2");
        desktop.ApiKey.Should().NotBeNullOrEmpty("kod ishlatilmagan — kompyuter oladi");
    }

    /// <summary>
    /// Server texnik rejimi (oy-exe 4b) o'rniga: taps / status yo'llari 503 (+ <see cref="RetryAfter"/> bo'lsa sarlavha), qolgani —
    /// haqiqiy server. <see cref="Requests"/> — handlerdan o'tgan barcha so'rovlar (pauzada tarmoq yo'qligini tekshirish uchun).
    /// </summary>
    private sealed class MaintenanceHandler : DelegatingHandler
    {
        public bool TapsDown { get; set; }
        public bool StatusDown { get; set; }
        public System.Net.Http.Headers.RetryConditionHeaderValue? RetryAfter { get; set; }
        public int Refused { get; private set; }
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var path = request.RequestUri!.AbsolutePath;
            if ((TapsDown && path == Oylik.Contracts.V2.ApiV2.Routes.TerminalTaps) || (StatusDown && path == Oylik.Contracts.V2.ApiV2.Routes.TerminalStatus))
            {
                Refused++;
                var down = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = JsonContent.Create(new { status = 503, code = "MAINTENANCE", title = "Server texnik rejimda" }),
                };
                down.Headers.RetryAfter = RetryAfter;
                return Task.FromResult(down);
            }
            return base.SendAsync(request, ct);
        }
    }

    /// <summary>B4 G5: ServerException.RetryAfter — soniya yoki sana (sana − hozir, o'tgan — 0); sarlavhasiz — null.</summary>
    [Fact]
    public async Task Server_exception_reads_retry_after_as_seconds_or_date()
    {
        async Task<ServerException> FailAsync(System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter)
        {
            var handler = new MaintenanceHandler { TapsDown = true, RetryAfter = retryAfter };
            var client = new ServerClient(_http.BaseAddress!.ToString(), null, _server.CreateDefaultClient(handler));
            var ex = await FluentActions.Awaiting(() => client.SendAsync<object>(HttpMethod.Post, Oylik.Contracts.V2.ApiV2.Routes.TerminalTaps, new { }))
                .Should().ThrowAsync<ServerException>();
            ex.Which.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
            ex.Which.Code.Should().Be("MAINTENANCE");
            return ex.Which;
        }

        (await FailAsync(new(TimeSpan.FromSeconds(120)))).RetryAfter.Should().Be(TimeSpan.FromSeconds(120));
        (await FailAsync(new(DateTimeOffset.UtcNow.AddSeconds(90)))).RetryAfter.Should().BeCloseTo(TimeSpan.FromSeconds(89), TimeSpan.FromSeconds(3));
        (await FailAsync(new(DateTimeOffset.UtcNow.AddMinutes(-5)))).RetryAfter.Should().Be(TimeSpan.Zero, "o'tgan sana — darhol");
        (await FailAsync(null)).RetryAfter.Should().BeNull();
    }

    [Fact]
    public async Task Maintenance_503_keeps_taps_in_the_outbox_until_the_server_is_back()
    {
        var (main, installationId) = await _server.RegisterAsync();
        await TestServer.PutEmployeesAsync(main, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var model = Model();
        (await model.JoinAsync(null, _http.BaseAddress!.ToString(), installationId.ToString(), await JoinCodeAsync(main, installationId))).Ok.Should().BeTrue();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        var maintenance = new MaintenanceHandler { TapsDown = true, StatusDown = true };
        var http = _server.CreateDefaultClient(maintenance);
        using var bridge = new AgentBridge(_store, _server.Clock, serverHttp: _ => http,
            terminalFactory: TerminalClient, discover: (_, _, _) => Task.FromResult<string?>(null),
            realtime: new RealtimeChannel(_ => _server.Server.CreateHandler(), Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling));
        var now = _server.Clock.GetUtcNow();
        _terminal.Events.Add((1, "1", now.AddHours(-2)));
        _terminal.Events.Add((2, "1", now.AddHours(-1)));

        // 1) Holat ham, tanishlar ham 503 (Retry-After'siz — pauza yo'q, har tick qayta) — terminaldan o'qildi, outbox'da qoladi.
        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(2);
        tick.EventsSent.Should().Be(0);
        tick.ServerError.Should().Contain("texnik rejim");
        (await _store.GetUnsentTapsAsync(10)).Should().HaveCount(2);

        // 2) Holat o'tdi, tanishlar hali 503 — yana outbox'da.
        maintenance.StatusDown = false;
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        tick = await bridge.TickAsync();
        tick.EventsSent.Should().Be(0);
        tick.ServerError.Should().Contain("texnik rejim");
        (await _store.GetUnsentTapsAsync(10)).Should().HaveCount(2);
        maintenance.Refused.Should().BeGreaterThanOrEqualTo(2, "holat va tanishlar yo'li rad etildi");

        // 3) Server qaytdi — keyingi siklda ikkalasi ham ketadi, takror yo'q.
        maintenance.TapsDown = false;
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.EventsAdded.Should().Be(0);
        tick.EventsSent.Should().Be(2);
        (await _store.GetUnsentTapsAsync(10)).Should().BeEmpty();
        (await main.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=10", Api.Json))!.Events.Should().HaveCount(2);
    }

    [Fact]
    public async Task Maintenance_retry_after_pauses_server_calls_up_to_five_minutes()
    {
        // B4 G5: 503 + Retry-After — sarlavhadagi vaqtgacha serverga so'rov yo'q (terminal o'qiladi, tanishlar outbox'da), so'ng davom;
        // Retry-After 5 daqiqadan uzun bo'lsa — 5 daqiqa.
        var (main, installationId) = await _server.RegisterAsync();
        await TestServer.PutEmployeesAsync(main, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var model = Model();
        (await model.JoinAsync(null, _http.BaseAddress!.ToString(), installationId.ToString(), await JoinCodeAsync(main, installationId))).Ok.Should().BeTrue();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        var maintenance = new MaintenanceHandler { TapsDown = true, StatusDown = true, RetryAfter = new(TimeSpan.FromSeconds(60)) };
        var http = _server.CreateDefaultClient(maintenance);
        var log = new List<string>();
        using var bridge = new AgentBridge(_store, _server.Clock, serverHttp: _ => http,
            terminalFactory: TerminalClient, discover: (_, _, _) => Task.FromResult<string?>(null),
            realtime: new RealtimeChannel(_ => _server.Server.CreateHandler(), Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling),
            log: l => { lock (log) log.Add(l); });
        var now = _server.Clock.GetUtcNow();
        _terminal.Events.Add((1, "1", now.AddHours(-2)));
        _terminal.Events.Add((2, "1", now.AddHours(-1)));

        // 1) 503 + Retry-After 60 s — pauza boshlandi.
        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(2);
        tick.EventsSent.Should().Be(0);
        tick.ServerError.Should().Contain("texnik rejim");
        log.Should().ContainSingle(l => l.StartsWith("Server texnik rejimda (503): serverga keyingi urinish 60 s dan keyin"));

        // 2) Server qaytdi, lekin Retry-After hali o'tmadi — serverga birorta so'rov yo'q; terminal o'qiladi, tanishlar outbox'da.
        maintenance.TapsDown = maintenance.StatusDown = false;
        _server.Clock.Advance(TimeSpan.FromSeconds(30));
        _terminal.Events.Add((3, "1", _server.Clock.GetUtcNow().AddMinutes(-3))); // 4-voqeadan > 2 daqiqa oldin (F1: 2 daqiqa ichidagi tanish Skipped)
        var requests = maintenance.Requests;
        tick = await bridge.TickAsync();
        maintenance.Requests.Should().Be(requests, "pauzada serverga murojaat yo'q");
        tick.EventsAdded.Should().Be(1, "terminal o'qish davom etadi");
        tick.EventsSent.Should().Be(0);
        tick.ServerError.Should().Contain("texnik rejim");
        (await _store.GetUnsentTapsAsync(10)).Should().HaveCount(3);

        // 3) Retry-After o'tdi — hammasi ketadi, takror yo'q.
        _server.Clock.Advance(TimeSpan.FromSeconds(31));
        tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.EventsSent.Should().Be(3);
        (await _store.GetUnsentTapsAsync(10)).Should().BeEmpty();

        // 4) Retry-After 1 soat — 5 daqiqaga qisiladi.
        maintenance.TapsDown = true;
        maintenance.RetryAfter = new(TimeSpan.FromHours(1));
        _terminal.Events.Add((4, "1", _server.Clock.GetUtcNow()));
        tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(0);
        log.Should().Contain(l => l.StartsWith("Server texnik rejimda (503): serverga keyingi urinish 300 s dan keyin (Retry-After 3600 s, 5 daqiqaga qisildi)"));
        maintenance.TapsDown = false;
        _server.Clock.Advance(TimeSpan.FromSeconds(299));
        requests = maintenance.Requests;
        (await bridge.TickAsync()).EventsSent.Should().Be(0);
        maintenance.Requests.Should().Be(requests, "5 daqiqa hali o'tmadi");
        _server.Clock.Advance(TimeSpan.FromSeconds(2));
        tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.EventsSent.Should().Be(1);
        (await main.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=10", Api.Json))!.Events.Should().HaveCount(4);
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

    /// <summary>
    /// 0.3.5 (Fable ko'rigi 1): xizmat + tray — ikki jarayon, bitta agent.db, har birida o'z <see cref="AgentStore"/>. Holatni (LastSyncAt) xizmat
    /// yozadi: tray'ning nusxasi eskiradi. (a) tray'ning «null» yozuvi (JOIN: LastSyncAt/EmployeesSyncedAt = null) eskirgan nusxada no-op bo'lmaydi;
    /// (b) Sozlamalar oynasi (model) xizmat yozgan holatni ko'radi — «Davom et» shunga bog'liq.
    /// </summary>
    [Fact]
    public async Task Tray_process_sees_and_resets_state_written_by_the_service_process()
    {
        using var tray = new AgentStore(new AppPaths(_home));
        await tray.OpenAsync();
        var synced = _server.Clock.GetUtcNow();
        await _store.UpdateCursorAsync(s => { s.LastSyncAt = synced; s.EmployeesSyncedAt = synced; });

        await tray.UpdateStateAsync(s => { s.LastSyncAt = null; s.EmployeesSyncedAt = null; }); // ApplyJoinAsync kabi — tray'da ular hali null
        await _store.RefreshAsync();
        _store.State.LastSyncAt.Should().BeNull("tray'ning null yozuvi bazaga yetdi");
        _store.State.EmployeesSyncedAt.Should().BeNull();

        await _store.UpdateCursorAsync(s => s.LastSyncAt = synced.AddMinutes(1)); // xizmatning keyingi tick'i
        var model = new AgentSettingsModel(tray, _server.Clock);
        (await model.LoadAsync()).EmployeesSynced.Should().BeTrue("xizmat yozgan LastSyncAt tray oynasida ko'rinadi");
        tray.State.LastSyncAt.Should().Be(synced.AddMinutes(1));
    }

    /// <summary>
    /// 6.1 + Fable ko'rigi 1: server kimligini (ServerId) xizmat o'rgandi — tray oynasi ochilganidan keyin. Tray'dan boshqa ID'li serverga
    /// ulanish baribir «boshqa server» deb to'xtaydi (kod/kalit yuborilmaydi), eskirgan «ID yo'q» nusxa bilan jim ulanib ketmaydi.
    /// </summary>
    [Fact]
    public async Task Tray_join_checks_the_server_id_the_service_learned_after_the_window_opened()
    {
        var (main, installationId) = await _server.RegisterAsync();
        using var tray = new AgentStore(new AppPaths(_home));
        await tray.OpenAsync();
        var model = new AgentSettingsModel(tray, _server.Clock, serverHttp: _ => _http, terminalClientFactory: TerminalClient);
        await model.LoadAsync();
        await _store.UpdateCursorAsync(st => st.ServerId = Guid.NewGuid()); // xizmat: OnServerIdLearned (avvalgi server)

        var r = await model.JoinAsync(null, _http.BaseAddress!.ToString(), installationId.ToString(), await JoinCodeAsync(main, installationId));
        r.Outcome.Should().Be(AgentJoinOutcome.DifferentServer);
        tray.Secrets.ServerApiKey.Should().BeNull("ulanmadi");
    }

    /// <summary>
    /// 0.3.5 F6 qabul testi — mijozda toza o'rnatma, manba terminal: bo'sh o'rnatma (0 xodim) + yangi agent (terminalsiz) → JOIN tekshiruvsiz →
    /// terminal (12 foydalanuvchi yuzi bilan, 1 tasi ismsiz; eski va yangi tanishlar) qo'shiladi → «Davom et»gacha terminalga hech narsa
    /// yozilmaydi/o'chirilmaydi → «Davom et» → serverda 11 xodim (tabel = EmployeeNo, ism — terminaldagi), yuzlari serverga ko'chadi,
    /// terminalda 12 yuz JOYIDA (UploadFace/yuz o'chirish/foydalanuvchi o'chirish yo'q, ismlar qayta yozilmaydi), faqat N kunlik tanishlar
    /// yetadi; keyingi tick'larda ham tegilmaydi; desktopda 1, 2, 7 nofaol qilinsa — faqat o'sha uchtasi terminaldan o'chadi.
    /// <paramref name="trayProcess"/> — xizmat + tray (mijozdagi rejim): Sozlamalar oynasi o'z AgentStore'i bilan (o'sha agent.db), sikl —
    /// xizmatniki; «Davom et» xizmat yozgan holatdan (LastSyncAt) ko'rinadi (Fable ko'rigi 1).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clean_install_takes_people_and_faces_from_the_terminal_without_touching_it(bool trayProcess)
    {
        var (main, installationId) = await _server.RegisterAsync(); // 0 xodim
        var url = _http.BaseAddress!.ToString();
        var mainKey = main.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).First();
        var desktop = new ServerClient(url, mainKey, await _server.AdminHttpAsync(mainKey));
        var now = _server.Clock.GetUtcNow();
        for (var i = 1; i <= 12; i++)
        {
            var no = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _terminal.Users[no] = (i == 12 ? "" : $"Sinov Xodim {i}", true);
            _terminal.Faces.Add(no);
        }
        _terminal.FilterByTime = true;
        _terminal.Events.Add((1, "1", now.AddDays(-10)));
        _terminal.Events.Add((2, "2", now.AddDays(-5)));
        _terminal.Events.Add((3, "1", now.AddDays(-2)));
        _terminal.Events.Add((4, "2", now.AddDays(-1)));
        _terminal.Events.Add((5, "3", now.AddHours(-2)));
        var users = _terminal.Users.ToDictionary(u => u.Key, u => u.Value);

        using var tray = trayProcess ? new AgentStore(new AppPaths(_home)) : null;
        if (tray is not null)
            await tray.OpenAsync();
        var model = new AgentSettingsModel(tray ?? _store, _server.Clock, serverHttp: _ => _http, terminalClientFactory: TerminalClient);
        await model.LoadAsync();
        var join = await model.JoinAsync(null, url, installationId.ToString(), await JoinCodeAsync(main, installationId));
        join.Outcome.Should().Be(AgentJoinOutcome.Joined, join.Error);
        join.Check.Should().BeNull("bo'sh agent — moslik tekshiruvi (G3) yo'q");
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false, initialLookBackDays: 3)).Ok.Should().BeTrue();
        (await model.LoadAsync()).NeedsImportConfirmation.Should().BeFalse("xodimlar serverdan hali tortilmagan");
        if (tray is not null)
            _store.ConfigFile.Load().Ok.Should().BeTrue(); // xizmatdagi agent.json kuzatuvchisi (1 s) o'rniga — tray yozgan manzil/terminal

        using var bridge = Bridge();
        for (var i = 0; i < 3; i++)
        {
            await bridge.TickAsync();
            _server.Clock.Advance(TimeSpan.FromSeconds(10));
        }
        (await model.LoadAsync()).NeedsImportConfirmation.Should().BeTrue("o'rnatmada xodim yo'q — «Davom et» kutiladi");
        AssertTerminalUntouched("«Davom et»dan oldin");
        (await main.GetFromJsonAsync<List<EmployeeDto>>(Api.Routes.Employees, Api.Json))!.Should().BeEmpty();

        await model.ConfirmImportAsync();
        for (var i = 0; i < 4; i++)
        {
            (await bridge.TickAsync()).ServerError.Should().BeNull();
            _server.Clock.Advance(Api.TerminalStatusInterval);
        }
        var employees = (await main.GetFromJsonAsync<List<EmployeeDto>>(Api.Routes.Employees, Api.Json))!;
        employees.Should().HaveCount(11, "ismsiz foydalanuvchi import qilinmaydi");
        employees.Select(e => (e.TabelNo, e.FullName)).Should().BeEquivalentTo(users.Where(u => u.Value.Name.Length > 0).Select(u => ((string?)u.Key, u.Value.Name)));
        foreach (var e in employees)
            (await desktop.GetFaceAsync(e.Id))!.JpegBase64.Should().Be(Convert.ToBase64String(FakeHikTerminal.JpegOf(e.TabelNo!)), "yuz terminaldan serverga ko'chdi");
        var events = (await main.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=100", Api.Json))!.Events;
        events.Should().HaveCount(3, "faqat 3 kunlik tanishlar");
        events.Should().OnlyContain(e => e.OccurredAt >= now.AddDays(-3));
        AssertTerminalUntouched("importdan keyin");

        for (var i = 0; i < 3; i++)
        {
            _server.Clock.Advance(TimeSpan.FromMinutes(6)); // xodimlar xavfsizlik ritmi — qayta pull
            await bridge.TickAsync();
        }
        AssertTerminalUntouched("keyingi tick'larda");

        var off = employees.Where(e => e.TabelNo is "1" or "2" or "7").Select(e => e with { IsActive = false }).ToArray();
        await TestServer.PutEmployeesAsync(main, off);
        _server.Clock.Advance(TimeSpan.FromMinutes(6));
        await bridge.TickAsync();
        _terminal.UserDeletes.Should().BeEquivalentTo(["1", "2", "7"], "faqat nofaol qilinganlar");
        _terminal.Users.Keys.Should().BeEquivalentTo(users.Keys.Except(["1", "2", "7"]), "ismsiz 12 ham joyida");
        _terminal.Faces.Should().HaveCount(9);
        _terminal.FaceUploads.Should().Be(0);
        _terminal.FaceDeletes.Should().Be(0);
        _terminal.UserWrites.Where(no => !_terminal.Users.GetValueOrDefault(no).Equals(users[no])).Should().BeEmpty("qolganlarning ismi o'sha");

        // G6-lite (c): import qilingan (belgida terminal ismi) xodim desktopda qayta nomlansa — terminalda yangi ism, yuz joyida.
        var third = employees.Single(e => e.TabelNo == "3");
        await TestServer.PutEmployeesAsync(main, third with { FullName = "Sinov Xodim Uchinchi" });
        _server.Clock.Advance(TimeSpan.FromMinutes(6));
        await bridge.TickAsync();
        _terminal.Users["3"].Should().Be(("Sinov Xodim Uchinchi", true));
        _terminal.Faces.Should().Contain("3");
        _terminal.FaceUploads.Should().Be(0);
        _terminal.FaceDeletes.Should().Be(0);
        _terminal.UserDeletes.Should().BeEquivalentTo(["1", "2", "7"]);

        void AssertTerminalUntouched(string when)
        {
            _terminal.UserDeletes.Should().BeEmpty(when);
            _terminal.FaceUploads.Should().Be(0, when);
            _terminal.FaceDeletes.Should().Be(0, when);
            _terminal.UserWrites.Where(no => !_terminal.Users.GetValueOrDefault(no).Equals(users[no])).Should().BeEmpty($"{when}: ism qayta yozilmaydi (yozilsa — aynan o'sha)");
            _terminal.Users.Should().BeEquivalentTo(users, when);
            _terminal.Faces.Should().HaveCount(12, when);
        }
    }

    /// <summary>
    /// 0.3.4 A4 + E2 (haqiqiy server): shu kompyuter (bir xil identifikator) shu o'rnatmaga agent sifatida yangi kod bilan qayta ulanadi —
    /// server eski agent kalitini bekor qiladi. Ulanish shu agentning tick'i davomida bo'ladi: tick'ning so'rovlari eski kalit bilan ketib
    /// 401 oladi — bu eskirgan xato ko'rsatilmaydi, keyingi tick yangi kalit bilan xatosiz. Eski kalit nusxasi bilan qolgan boshqa agent
    /// (boshqa papka — 0.3.4 gacha shunday ikkinchi agent ishlab ketardi) — «kalit bekor qilingan … qaytadan ulaning», xom 401 emas.
    /// <paramref name="trayProcess"/> — xizmat rejimi: JOIN tray jarayonida (o'z AgentStore'i, kalit agent.secrets orqali).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejoin_revokes_the_old_key_quietly_mid_tick_and_a_leftover_copy_is_told_to_reconnect(bool trayProcess)
    {
        using var computer = Oylik.Core.MachineIdentity.Use(_ => "0123456789abcdef0123456789abcdef");
        var (main, installationId) = await _server.RegisterAsync();
        await TestServer.PutEmployeesAsync(main, TestServer.Employee("Олим ака") with { TabelNo = "1" });
        var url = _http.BaseAddress!.ToString();
        (await Model().JoinAsync(null, url, installationId.ToString(), await JoinCodeAsync(main, installationId))).Ok.Should().BeTrue();
        var oldKey = _store.Secrets.ServerApiKey!;
        using (var first = Bridge())
            (await first.TickAsync()).ServerError.Should().BeNull("birinchi kalit ishlaydi");

        using var leftover = new AgentStore(new AppPaths(Path.Combine(_home, "eski-nusxa")));
        await leftover.OpenAsync();
        leftover.Secrets.SetServerApiKey(oldKey);
        await leftover.SaveConfigAsync(c => c.WithServer(null, url));
        await leftover.UpdateStateAsync(st => st.InstallationId = installationId);

        using var tray = trayProcess ? new AgentStore(new AppPaths(_home)) : null;
        if (tray is not null)
            await tray.OpenAsync();
        var trayModel = new AgentSettingsModel(tray ?? _store, _server.Clock, serverHttp: _ => _http, terminalClientFactory: TerminalClient);
        await trayModel.LoadAsync();
        var code = await JoinCodeAsync(main, installationId);
        AgentJoinResult? rejoined = null;
        var midTick = new BeforeFirstRequest(_server.Server.CreateHandler(), async () =>
            rejoined = await trayModel.JoinAsync(null, url, installationId.ToString(), code));

        using var bridge = new AgentBridge(_store, _server.Clock, serverHttp: _ => new HttpClient(midTick),
            terminalFactory: TerminalClient, discover: (_, _, _) => Task.FromResult<string?>(null),
            realtime: new RealtimeChannel(_ => _server.Server.CreateHandler(), Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling));
        var tick = await bridge.TickAsync(); // yangi sikl — birinchi tick xodimlarni serverdan so'raydi (eski kalit bilan)

        rejoined.Should().NotBeNull("JOIN tick'ning birinchi so'rovidan oldin bajarildi");
        rejoined!.Ok.Should().BeTrue(rejoined.Error);
        (tray ?? _store).State.AgentId.Should().BeNull("JOIN agent Id'ni tozaladi — server yangisini holat javobida beradi");
        (tray ?? _store).Secrets.ServerApiKey.Should().NotBe(oldKey);
        var probe = _server.CreateClient();
        probe.DefaultRequestHeaders.Add(Api.ApiKeyHeader, oldKey);
        (await probe.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "E2: server eski kalitni bekor qildi");
        tick.ServerError.Should().BeNull("eski kalit bilan kelgan 401 — qayta ulanish paytidagi eskirgan xato");
        bridge.Status.SyncError.Should().BeNull();

        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull("yangi kalit bilan");
        tick.StatusReported.Should().BeTrue("holat yangi kalit bilan qabul qilindi");
        _store.State.AgentId.Should().NotBeNull("server yangi kalit egasiga agent Id berdi");
        _store.State.EmployeesSyncedAt.Should().NotBeNull();
        bridge.Status.Health.Should().NotBe(AgentHealth.Error);

        using var stale = new AgentBridge(leftover, _server.Clock, serverHttp: _ => _http,
            terminalFactory: TerminalClient, discover: (_, _, _) => Task.FromResult<string?>(null),
            realtime: new RealtimeChannel(_ => _server.Server.CreateHandler(), Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling));
        var staleTick = await stale.TickAsync();
        staleTick.ServerError.Should().Contain("Server kaliti bekor qilingan").And.Contain("qaytadan ulaning").And.NotContain("401");
        stale.Status.SyncError.Should().Be(staleTick.ServerError);
    }

    /// <summary>Birinchi so'rovdan oldin amalni bajaradi (masalan qayta ulanish), so'ng so'rovni o'z holicha (eski kalit bilan) serverga uzatadi.</summary>
    private sealed class BeforeFirstRequest(HttpMessageHandler inner, Func<Task> action) : DelegatingHandler(inner)
    {
        private int _started;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
                await action();
            return await base.SendAsync(request, ct);
        }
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
