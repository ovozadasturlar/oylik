using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Data.Sqlite;
using Oylik.Contracts;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;

namespace Oylik.Server.Tests;

/// <summary>
/// 6.1 agent qismi: ikki manzil (lokal asosiy, global zaxira), server kimligi (ServerId agent.db da; boshqa ID'li manzilga kalit
/// ketmaydi; ikki xil ID saqlanmaydi; o'tish tasdiq bilan — kalit bekor), LAN qidiruvi (faqat global yozilganda lokal to'ladi),
/// yo'l almashsa hub tirik manzil bilan qayta quriladi, ulanish Dispose, o'rtada uzilgan POST zaxirada takrorlanmaydi — outbox
/// keyingi tick'da. Manzillar — hujjatlar diapazoni / example (mijoz manzili yo'q).
/// </summary>
public sealed class AgentConnectionTests : IAsyncLifetime
{
    private const string Local = "http://192.0.2.19:5000";
    private const string Global = "https://oylik.example.com";
    private const string Other = "https://other.example.com";

    private readonly TestServer _server = new();
    private readonly TestServer _other = new(); // boshqa server — boshqa ServerId
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-agent-conn-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHikTerminal _terminal = new();
    private AgentStore _store = null!;
    private Gate _local = null!;
    private Gate _global = null!;
    private Gate _otherGate = null!;
    private Guid _serverId;
    private Guid _otherId;
    private HttpClient _main = null!;
    private Guid _installationId;

    /// <summary>Manzil: so'rovlarni/kalitli so'rovlarni sanaydi; Down — ulanish o'rnatilmaydi; FailPath — yo'lga qarab xato.</summary>
    private sealed class Gate(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public Func<Exception>? Down { get; set; }
        public Func<string, Exception?>? FailPath { get; set; }
        public List<string> Paths { get; } = [];
        public int KeyedRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Paths)
                Paths.Add(path);
            if (request.Headers.Contains(Api.ApiKeyHeader))
                KeyedRequests++;
            if (Down is { } down)
                throw down();
            if (FailPath?.Invoke(path) is { } ex)
                throw ex;
            return base.SendAsync(request, ct);
        }
    }

    private static Exception Refused() => new HttpRequestException(HttpRequestError.ConnectionError, "ulanish rad etildi");

    /// <summary>Serverga yetib borib javobsiz uzildi — zaxiraga o'tish sababi EMAS, takrorlanmaydi.</summary>
    private static Exception Broken() => new HttpRequestException(HttpRequestError.Unknown, "uzilish");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_home);
        _store = new AgentStore(new AppPaths(_home));
        await _store.OpenAsync();
        _local = new Gate(_server.Server.CreateHandler());
        _global = new Gate(_server.Server.CreateHandler());
        _otherGate = new Gate(_other.Server.CreateHandler());
        _serverId = (await _server.CreateClient().GetFromJsonAsync<HealthResponse>(Api.Routes.Health, Api.Json))!.ServerId!.Value;
        _otherId = (await _other.CreateClient().GetFromJsonAsync<HealthResponse>(Api.Routes.Health, Api.Json))!.ServerId!.Value;
        _otherId.Should().NotBe(_serverId);
        (_main, _installationId) = await _server.RegisterAsync();
        await TestServer.PutEmployeesAsync(_main, TestServer.Employee("Олим ака") with { TabelNo = "1" });
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        _server.Dispose();
        _other.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private HttpClient Http(string url) => new(url switch
    {
        Local => _local,
        Global => _global,
        Other => _otherGate,
        _ => throw new InvalidOperationException($"Noma'lum manzil: {url}"),
    }, disposeHandler: false);

    private HikTerminalClient TerminalClient(string url, string pass) => new(url, "admin", pass, new HttpClient(_terminal));

    private AgentSettingsModel Model(List<string>? log = null, ServerDiscovery? discovery = null) =>
        new(_store, _server.Clock, serverHttp: Http, terminalClientFactory: TerminalClient, log: log is null ? null : log.Add, discovery: discovery);

    private AgentBridge Bridge(List<string>? log = null, List<string>? hubUrls = null, ServerDiscovery? discovery = null) =>
        new(_store, _server.Clock, serverHttp: Http, terminalFactory: TerminalClient,
            discover: (_, _, _) => Task.FromResult<string?>(null),
            realtime: new RealtimeChannel(url =>
            {
                hubUrls?.Add(url);
                return _server.Server.CreateHandler();
            }, HttpTransportType.LongPolling),
            log: log is null ? null : log.Add,
            serverDiscovery: discovery);

    private async Task<string> JoinCodeAsync(HttpClient main, Guid installationId)
    {
        var res = await (await _server.AdminAsync(main)).PostAsJsonAsync(Api.Routes.JoinCodes(installationId), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
    }

    private async Task<AgentJoinResult> JoinAsync(AgentSettingsModel model, string? local, string? global, bool switchConfirmed = false)
    {
        var code = await JoinCodeAsync(_main, _installationId);
        return await model.JoinAsync(local, global, _installationId.ToString(), code, switchConfirmed: switchConfirmed);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(until, because);
            await Task.Delay(50);
        }
    }

    private static NetInterface Nic(string ip) => new("Ethernet", "Ethernet", NetworkInterfaceType.Ethernet, true, [IPAddress.Parse(ip)], true);

    // ---------- Kimlik ----------

    [Fact]
    public async Task Join_remembers_server_id_and_the_bridge_learns_it_when_missing()
    {
        var model = Model();
        var r = await JoinAsync(model, Local, Global);
        r.Ok.Should().BeTrue(r.Error);
        r.ServerId.Should().Be(_serverId);
        _store.State.ServerId.Should().Be(_serverId, "birinchi muvaffaqiyatli ulanishda eslab qolinadi");
        model.Current!.ServerId.Should().Be(_serverId);
        _otherGate.Paths.Should().BeEmpty();

        // Eski agent.db (ID yo'q): sikl birinchi ulanishda ID'ni bilib saqlaydi.
        await _store.UpdateCursorAsync(s => s.ServerId = null);
        var log = new List<string>();
        using var bridge = Bridge(log);
        var tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        _store.State.ServerId.Should().Be(_serverId);
        log.Should().Contain(l => l.Contains("Server ID eslab qolindi"));
        bridge.Connection!.KnownServerId.Should().Be(_serverId);
        bridge.Connection.Route.Should().Be(ServerRoute.Local);
        _local.Paths[0].Should().Be(Api.Routes.Health, "kalitdan oldin kimlik");
        _global.Paths.Should().OnlyContain(p => p == Api.Routes.Health, "lokal tirik — globalga faqat sozlamadagi kimlik tekshiruvi (JOIN)");
        _global.KeyedRequests.Should().Be(0);
    }

    [Fact]
    public async Task Key_is_not_sent_to_an_address_that_belongs_to_another_server()
    {
        var model = Model();
        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        // Sozlamada global manzil boshqa serverga ko'rsatib qolgan (masalan domen boshqa korxonaga o'tgan) va lokal o'chgan.
        await _store.SaveConfigAsync(c => c.WithServer(c.Server.LocalUrl, Other));
        _local.Down = Refused;

        var log = new List<string>();
        using var bridge = Bridge(log);
        var tick = await bridge.TickAsync();
        tick.ServerError.Should().Contain("boshqa serverga tegishli");
        bridge.Status.SyncError.Should().Contain("boshqa serverga tegishli");
        _otherGate.KeyedRequests.Should().Be(0, "begona serverga kalit ketmaydi");
        _otherGate.Paths.Should().OnlyContain(p => p == Api.Routes.Health);
        _store.Secrets.ServerApiKey.Should().NotBeNull("kalit saqlanib qoladi");

        // Lokal qaytdi — keyingi tick'da odatdagidek.
        _local.Down = null;
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        bridge.Connection!.Route.Should().Be(ServerRoute.Local);
        _otherGate.KeyedRequests.Should().Be(0);
    }

    [Fact]
    public async Task Addresses_of_two_different_servers_are_not_saved()
    {
        var model = Model();
        (await JoinAsync(model, Local, Other)).Outcome.Should().Be(AgentJoinOutcome.TwoServers, "hali hech narsa eslab qolinmagan bo'lsa ham");
        _store.Secrets.ServerApiKey.Should().BeNull();
        _otherGate.KeyedRequests.Should().Be(0);
        _local.KeyedRequests.Should().Be(0);

        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        var saved = 0;
        model.Saved += () => saved++;
        (await model.SaveServerUrlsAsync(Local, Other)).Outcome.Should().Be(AgentUrlsOutcome.TwoServers);
        saved.Should().Be(0);
        _store.Config.Server.GlobalUrl.Should().Be(Global, "saqlanmadi");
        _otherGate.KeyedRequests.Should().Be(0);
    }

    [Fact]
    public async Task Switching_to_another_server_needs_confirmation_and_drops_the_key()
    {
        var model = Model();
        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        var key = _store.Secrets.ServerApiKey;
        using var bridge = Bridge();
        (await bridge.TickAsync()).ServerError.Should().BeNull();
        await WaitUntilAsync(() => bridge.Realtime.State == RealtimeState.Connected, "hub ochiladi");

        // Tasdiqsiz — hech narsa o'zgarmaydi (oyna «Yo'q» standart).
        var r = await model.SaveServerUrlsAsync(null, Other);
        r.Outcome.Should().Be(AgentUrlsOutcome.DifferentServer);
        r.ServerId.Should().Be(_otherId);
        _store.Secrets.ServerApiKey.Should().Be(key);
        _store.State.ServerId.Should().Be(_serverId);
        _store.Config.Server.GlobalUrl.Should().Be(Global);
        _otherGate.KeyedRequests.Should().Be(0);

        // «Ha» — yangi ID, kalit bekor, Kompyuter ID qoladi; sikl: server yo'q, hub to'xtaydi.
        var saved = 0;
        model.Saved += () => saved++;
        await model.SwitchServerAsync(r.ServerId, null, Other);
        saved.Should().Be(1);
        _store.State.ServerId.Should().Be(_otherId);
        _store.Secrets.ServerApiKey.Should().BeNull();
        _store.ServerConfigured.Should().BeFalse();
        _store.State.InstallationId.Should().Be(_installationId);
        _store.Config.Server.GlobalUrl.Should().Be(Other);
        _store.Config.Server.LocalUrl.Should().BeNull();
        model.Current!.ServerConfigured.Should().BeFalse();
        var tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        bridge.Status.ServerConfigured.Should().BeFalse();
        bridge.Realtime.State.Should().Be(RealtimeState.Off);
        bridge.Connection.Should().BeNull("eski ulanish yopildi");
        _otherGate.KeyedRequests.Should().Be(0);
    }

    [Fact]
    public async Task Join_on_another_server_after_confirmation_replaces_the_identity()
    {
        var model = Model();
        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        var oldKey = _store.Secrets.ServerApiKey;

        // Boshqa serverdagi o'rnatmaga ulanish: avval tasdiq so'raladi (kod yuborilmaydi), tasdiq bilan — yangi kimlik va kalit.
        var (otherMain, otherInstallation) = await _other.RegisterAsync("Boshqa");
        var res = await (await _other.AdminAsync(otherMain)).PostAsJsonAsync(Api.Routes.JoinCodes(otherInstallation), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json);
        var code = (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var r = await model.JoinAsync(null, Other, otherInstallation.ToString(), code);
        r.Outcome.Should().Be(AgentJoinOutcome.DifferentServer);
        r.ServerId.Should().Be(_otherId);
        _otherGate.KeyedRequests.Should().Be(0);
        _otherGate.Paths.Should().NotContain(p => p.Contains("join", StringComparison.OrdinalIgnoreCase), "kod yuborilmadi");
        _store.Secrets.ServerApiKey.Should().Be(oldKey);

        r = await model.JoinAsync(null, Other, otherInstallation.ToString(), code, switchConfirmed: true);
        r.Ok.Should().BeTrue(r.Error);
        _store.State.ServerId.Should().Be(_otherId);
        _store.Secrets.ServerApiKey.Should().NotBe(oldKey);
        _store.State.InstallationId.Should().Be(otherInstallation);
        _store.Config.Server.GlobalUrl.Should().Be(Other);
    }

    [Fact]
    public async Task Address_without_server_id_is_rejected_once_an_id_is_remembered()
    {
        var model = Model();
        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        // Global manzil ID qaytarmaydigan eski serverga (health'da serverId yo'q) — qabul qilinmaydi.
        _global.FailPath = null;
        var hidden = new HidingGate(_server.Server.CreateHandler());
        var model2 = new AgentSettingsModel(_store, _server.Clock, serverHttp: u => u == Global ? new HttpClient(hidden, disposeHandler: false) : Http(u));
        (await model2.SaveServerUrlsAsync(null, Global)).Outcome.Should().Be(AgentUrlsOutcome.ServerIdMissing);
        _store.Config.Server.LocalUrl.Should().Be(Local, "saqlanmadi");
    }

    /// <summary>Health javobidan serverId/lanPort olib tashlanadi (eski server).</summary>
    private sealed class HidingGate(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.RequestUri!.AbsolutePath != Api.Routes.Health)
                return response;
            var h = (await response.Content.ReadFromJsonAsync<HealthResponse>(Api.Json, ct))!;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HealthResponse(h.Status, h.ServerTime, h.Version), options: Api.Json) };
        }
    }

    // ---------- LAN qidiruvi ----------

    [Fact]
    public async Task Only_global_address_triggers_lan_discovery_and_fills_the_local_one()
    {
        const string found = "http://192.168.7.23:5000";
        var probed = new List<string>();
        var answer = found;
        var discovery = new ServerDiscovery(_server.Clock, () => [Nic("192.168.7.10")], (url, _) =>
        {
            lock (probed)
                probed.Add(url);
            return Task.FromResult<HealthResponse?>(url == answer ? new HealthResponse("ok", _server.Clock.GetUtcNow(), "1", _serverId, 5000) : null);
        });
        var log = new List<string>();
        var model = Model(log, discovery);

        // JOIN faqat global bilan → topilgan lokal avtomatik saqlanadi (global qoladi).
        var r = await JoinAsync(model, null, Global);
        r.Ok.Should().BeTrue(r.Error);
        r.FoundLocalUrl.Should().Be(found);
        _store.Config.Server.LocalUrl.Should().Be(found);
        _store.Config.Server.GlobalUrl.Should().Be(Global);
        model.Current!.LocalServerUrl.Should().Be(found);
        probed.Should().Contain(found).And.OnlyContain(u => u.StartsWith("http://192.168.7.", StringComparison.Ordinal));
        log.Should().Contain(l => l.Contains("lokal manzili topildi"));

        // «Manzillarni saqlash» faqat global bilan, topilmasa — lokal o'zgarmaydi (bo'sh qoladi, faqat domen).
        answer = "";
        probed.Clear();
        r = null;
        var u = await model.SaveServerUrlsAsync(null, Global);
        u.Ok.Should().BeTrue(u.Error);
        u.FoundLocalUrl.Should().BeNull();
        probed.Should().NotBeEmpty("majburiy qidiruv (force) — 5 daqiqa cheklovi yo'q");
        _store.Config.Server.LocalUrl.Should().BeNull();

        // Lokal yozilgan bo'lsa qidiruv yo'q.
        probed.Clear();
        (await model.SaveServerUrlsAsync(Local, Global)).Ok.Should().BeTrue();
        probed.Should().BeEmpty();
    }

    // ---------- Yo'l almashuvi, hub, Dispose, idempotentlik ----------

    [Fact]
    public async Task Route_change_rebuilds_the_hub_with_the_live_address()
    {
        var model = Model();
        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        var hubUrls = new List<string>();
        using var bridge = Bridge(hubUrls: hubUrls);
        (await bridge.TickAsync()).ServerError.Should().BeNull();
        await WaitUntilAsync(() => bridge.Realtime.State == RealtimeState.Connected, "hub lokal orqali");
        hubUrls.Should().Equal(Local);

        // Lokal o'chdi → shu so'rov globalga, keyingilar globalda; hub tirik manzil bilan qayta quriladi.
        _local.Down = Refused;
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        var tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        bridge.Connection!.Route.Should().Be(ServerRoute.Global);
        bridge.Connection.HubBaseUrl.Should().Be(Global);
        await WaitUntilAsync(() => hubUrls.Count == 2 && bridge.Realtime.State == RealtimeState.Connected, "hub global orqali");
        hubUrls.Should().Equal(Local, Global);

        // Globalda turganda so'rovlar lokalga urinmaydi (faqat fon tekshiruvi).
        var before = _local.Paths.Count;
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        (await bridge.TickAsync()).ServerError.Should().BeNull();
        _local.Paths.Count.Should().Be(before, "har so'rovda lokalga qayta urinish taqiq");
    }

    [Fact]
    public async Task Connection_is_disposed_when_replaced_and_when_the_bridge_is_disposed()
    {
        var model = Model();
        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        var bridge = Bridge();
        (await bridge.TickAsync()).ServerError.Should().BeNull();
        var first = bridge.Connection!;

        // Manzil o'zgardi (sozlama) → yangi ulanish, eskisi yopiq.
        (await model.SaveServerUrlsAsync(Local, null)).Ok.Should().BeTrue();
        (await bridge.TickAsync()).ServerError.Should().BeNull();
        var second = bridge.Connection!;
        second.Should().NotBeSameAs(first);
        second.GlobalUrl.Should().BeNull();
        await first.Invoking(c => c.RunAsync(x => x.HealthAsync())).Should().ThrowAsync<ObjectDisposedException>();

        bridge.Dispose();
        await second.Invoking(c => c.RunAsync(x => x.HealthAsync())).Should().ThrowAsync<ObjectDisposedException>();
        bridge.Connection.Should().BeNull();
    }

    [Fact]
    public async Task Interrupted_event_post_is_not_retried_on_the_backup_but_resent_next_tick()
    {
        var model = Model();
        (await JoinAsync(model, Local, Global)).Ok.Should().BeTrue();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();
        _terminal.Events.Add((7, "1", _server.Clock.GetUtcNow().AddMinutes(-10)));
        using var bridge = Bridge();

        // Tanish POST (v2 taps) serverga yetib borib uzildi — zaxirada takrorlanmaydi (yozuv ikki marta tushmasin), outbox'da qoladi.
        var taps = Oylik.Contracts.V2.ApiV2.Routes.TerminalTaps;
        _local.FailPath = p => p == taps ? Broken() : null;
        var tick = await bridge.TickAsync();
        tick.EventsAdded.Should().Be(1);
        tick.EventsSent.Should().Be(0);
        tick.ServerError.Should().NotBeNull();
        _global.Paths.Should().NotContain(taps, "o'rtada uzilgan so'rov zaxirada takrorlanmaydi");
        (await _store.GetUnsentTapsAsync(10)).Should().ContainSingle();
        bridge.Connection!.Preferred.Should().Be(ServerRoute.Local, "zaxiraga o'tilmadi");

        // Keyingi tick — o'sha tanish (idempotent kalit) qayta yuboriladi; serverda bitta voqea.
        _local.FailPath = null;
        _server.Clock.Advance(TimeSpan.FromSeconds(10));
        tick = await bridge.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.EventsSent.Should().Be(1);
        (await _store.GetUnsentTapsAsync(10)).Should().BeEmpty();
        var events = await _main.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0&limit=10", Api.Json);
        events!.Events.Should().ContainSingle().Which.DeviceId.Should().Be(AgentAttendance.DeviceId(FakeHikTerminal.Serial), "DeviceId agentdan (v2 status)");
    }
}
