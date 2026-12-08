using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Oylik.Contracts;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;
using Oylik.Legacy;
using Oylik.Legacy.Sync;

namespace Oylik.Server.Tests.EndToEnd;

/// <summary>
/// Mijoz topologiyasi bitta jarayonda (reja-server-markaz.md §3.12): bitta server + IKKI desktop (har biri o'z bazasi va
/// <see cref="ServerSync"/>) + ikki zavod agenti (har biri o'z agent.db va soxta terminali) + telefon. Hammasi deterministik:
/// agent — <see cref="AgentBridge.TickAsync"/>, desktop — <see cref="ServerSync.RunAsync"/> (fon sikllari/realtime yo'q).
/// </summary>
/// <remarks>
/// Keyingi ssenariylar (skelet shu): eski versiya bazasidan o'tish (import-legacy, Bosqich 7 B1), ikki desktopda bir katakni
/// tahrir (409), telefon tanishi → ikkala desktop, agent qayta ulanishi. Bosqich 7 da desktop tugunlari API klientiga almashadi.
/// </remarks>
internal sealed class ClientTopology : IAsyncDisposable
{
    public TestServer Server { get; } = new();
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "oylik-topology-" + Guid.NewGuid().ToString("N"));
    public HttpClient Http { get; }
    public string Url { get; }
    private readonly List<IDisposable> _owned = [];

    public ClientTopology()
    {
        Http = Server.CreateClient();
        Url = Http.BaseAddress!.ToString();
    }

    public FakeClock Clock => Server.Clock;

    /// <summary>Desktop nusxasi: o'z OYLIK_HOME papkasi, baza, sinxron.</summary>
    /// <param name="http">Shu desktopning o'z klienti — sessiyasi o'z kaliti bilan (B4 1i: boshqa kalit bilan sessiya 401).</param>
    public sealed class DesktopNode(string name, PayrollService service, ServerSync sync, HttpClient http)
    {
        public string Name => name;
        public HttpClient Http => http;
        public PayrollService Service => service;
        public ServerClient Client => new(service.Settings.ServerUrl!, service.Settings.ApiKey, http);
        public Guid InstallationId => service.Settings.InstallationId;
        public Task SyncAsync() => sync.RunAsync(Client);
    }

    /// <summary>Zavod agenti: o'z agent.db, soxta terminal (seriya bilan).</summary>
    public sealed class AgentNode(string name, AgentStore store, AgentBridge bridge, FakeHikTerminal terminal)
    {
        public string Name => name;
        public AgentStore Store => store;
        public AgentBridge Bridge => bridge;
        public FakeHikTerminal Terminal => terminal;
        public Guid TerminalDeviceId => AgentAttendance.DeviceId(terminal.SerialNo);
        public Task<AgentBridgeTick> TickAsync() => bridge.TickAsync();
    }

    private async Task<DesktopNode> OpenDesktopAsync(string name)
    {
        var paths = new AppPaths(Path.Combine(Root, name));
        paths.EnsureCreated();
        var service = new PayrollService(paths, Clock);
        await service.InitializeAsync(dailyBackup: false);
        _owned.Add(service);
        var sync = new ServerSync(service);
        service.EmployeesChanged += (_, _) => sync.EmployeesDirty = true; // SyncService kabi
        return new DesktopNode(name, service, sync, Server.CreateClient());
    }

    /// <summary>Asosiy desktop: ro'yxatdan o'tadi (o'rnatma yaratiladi).</summary>
    public async Task<DesktopNode> RegisterDesktopAsync(string name = "desktop-1")
    {
        var node = await OpenDesktopAsync(name);
        var reg = await new ServerClient(Url, null, Http).RegisterAsync("Korxona", TestServer.RegistrationKey, node.InstallationId);
        Server.Remember(reg);
        // B4 (1b): eski desktop sinxroni qurilmalar ro'yxatini ham oladi — sinovda admin sessiyasi bilan; B4 (1i): o'z kaliti bilan ochilgan
        node.Http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await Server.AdminTokenAsync(reg.ApiKey));
        await node.Service.SaveServerConnectionAsync(null, Url, reg.ApiKey);
        return node;
    }

    /// <summary>B4 (1b): join kodi — asosiy desktop kaliti + admin sessiyasi.</summary>
    private async Task<ServerClient> AdminClientAsync(DesktopNode main) =>
        new(Url, main.Service.Settings.ApiKey, await Server.AdminHttpAsync(main.Service.Settings.ApiKey!, main.InstallationId));

    /// <summary>Ikkinchi desktop: mavjud o'rnatmaga ulanish kodi bilan.</summary>
    public async Task<DesktopNode> JoinDesktopAsync(DesktopNode main, string name)
    {
        var node = await OpenDesktopAsync(name);
        var code = await (await AdminClientAsync(main)).CreateJoinCodeAsync(main.InstallationId);
        var join = await new ServerClient(Url, null, Http).JoinAsync(main.InstallationId, code.Code, name);
        await node.Service.SaveJoinedInstallationAsync(null, Url, join.InstallationId, join.ApiKey, join.TabelBase);
        node.Http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await Server.AdminTokenAsync(join.ApiKey, main.InstallationId));
        return node;
    }

    /// <summary>
    /// 0.3.4: har agent — alohida kompyuter. Bitta jarayonda hammasining nomi «{MachineName} (agent)» — identifikatorsiz server ularni
    /// shu kompyuterdan qayta ulanish deb bir-birining o'rniga bekor qilardi; shu JOIN oqimiga o'z identifikatori beriladi.
    /// </summary>
    private static async Task<T> JoinAsAnotherComputerAsync<T>(string name, Func<Task<T>> join)
    {
        using var _ = Oylik.Core.MachineIdentity.Use(_ => Oylik.Core.MachineIdentity.FromMachineGuid("sinov-" + name));
        return await join();
    }

    /// <summary>Agent: tray «Sozlamalar» mantig'i bilan JOIN (Kind=Agent) + terminal; keyin tick'lar qo'lda.</summary>
    public async Task<AgentNode> AddAgentAsync(DesktopNode main, string name, string terminalSerial, string terminalIp)
    {
        var home = Path.Combine(Root, name);
        Directory.CreateDirectory(home);
        var store = new AgentStore(new AppPaths(home));
        await store.OpenAsync();
        _owned.Add(store);
        var terminal = new FakeHikTerminal { SerialNo = terminalSerial };
        HikTerminalClient TerminalClient(string url, string password) => new(url, "admin", password, new HttpClient(terminal));
        var model = new AgentSettingsModel(store, Clock, serverHttp: _ => Server.CreateClient(), terminalClientFactory: TerminalClient);
        var code = (await (await AdminClientAsync(main)).CreateJoinCodeAsync(main.InstallationId, ClientKind.Agent)).Code;
        var joined = await JoinAsAnotherComputerAsync(name, () => model.JoinAsync(null, Url, main.InstallationId.ToString(), code));
        joined.Ok.Should().BeTrue($"{name} JOIN: {joined}");
        var saved = await model.SaveTerminalAsync(terminalIp, "pass", enabled: true, requireConfirm: false);
        saved.Ok.Should().BeTrue($"{name} terminal: {saved}");
        var bridge = new AgentBridge(store, Clock, serverHttp: _ => Server.CreateClient(), terminalFactory: TerminalClient,
            discover: (_, _, _) => Task.FromResult<string?>(null), options: new AgentBridgeOptions { AgentName = name });
        _owned.Add(bridge);
        return new AgentNode(name, store, bridge, terminal);
    }

    /// <summary>Bosqich 8: bitta agent, BIR NECHTA soxta terminal (agent.json: seriya aniqlanadi, eshik nomi, rejim).</summary>
    public sealed class MultiAgentNode(string name, AgentStore store, AgentBridge bridge, IReadOnlyList<FakeHikTerminal> terminals, Func<AgentBridge> restart)
    {
        public string Name => name;
        public AgentStore Store => store;
        public AgentBridge Bridge { get; private set; } = bridge;
        public IReadOnlyList<FakeHikTerminal> Terminals => terminals;
        public Task<AgentBridgeTick> TickAsync() => Bridge.TickAsync();
        internal void Replace(AgentBridge next) => Bridge = next;
        internal Func<AgentBridge> Restart => restart;
    }

    /// <summary>Agent + terminallar ro'yxati (manzil → soxta terminal; vaqt API'si yo'q — soat farqi o'lchanmaydi). Terminal tartibi — ro'yxat tartibi.</summary>
    public async Task<MultiAgentNode> AddAgentAsync(DesktopNode main, string name, params (string Serial, string Ip, string DoorName, TerminalMode Mode)[] terminals)
    {
        var home = Path.Combine(Root, name);
        Directory.CreateDirectory(home);
        var store = new AgentStore(new AppPaths(home));
        await store.OpenAsync();
        _owned.Add(store);
        var fakes = terminals.ToDictionary(t => HikTerminalClient.NormalizeUrl(t.Ip), t => new FakeHikTerminal { SerialNo = t.Serial, LocalTime = null });
        HikTerminalClient TerminalClient(string url, string password) => new(url, "admin", password, new HttpClient(fakes[HikTerminalClient.NormalizeUrl(url)]));
        var model = new AgentSettingsModel(store, Clock, serverHttp: _ => Server.CreateClient(), terminalClientFactory: TerminalClient);
        var code = (await (await AdminClientAsync(main)).CreateJoinCodeAsync(main.InstallationId, ClientKind.Agent)).Code;
        var joined = await JoinAsAnotherComputerAsync(name, () => model.JoinAsync(null, Url, main.InstallationId.ToString(), code));
        joined.Ok.Should().BeTrue($"{name} JOIN: {joined}");
        foreach (var t in terminals)
        {
            var saved = await model.SaveTerminalAsync(new TerminalConfig { Name = t.DoorName, Url = t.Ip, Mode = t.Mode }, "pass");
            saved.Ok.Should().BeTrue($"{name} terminal {t.DoorName}: {saved.Outcome} {saved.Error}");
            saved.Terminal!.Serial.Should().Be(t.Serial, "seriya qurilmadan");
        }
        AgentBridge NewBridge()
        {
            var b = new AgentBridge(store, Clock, serverHttp: _ => Server.CreateClient(), terminalFactory: TerminalClient,
                discover: (_, _, _) => Task.FromResult<string?>(null), options: new AgentBridgeOptions { AgentName = name });
            _owned.Add(b);
            return b;
        }
        return new MultiAgentNode(name, store, NewBridge(), terminals.Select(t => fakes[HikTerminalClient.NormalizeUrl(t.Ip)]).ToList(), NewBridge);
    }

    /// <summary>Agent jarayoni qayta ishga tushdi: yangi sikl, o'sha agent.db/agent.json (xotiradagi holat yo'qoladi).</summary>
    public MultiAgentNode RestartAgent(MultiAgentNode agent)
    {
        agent.Replace(agent.Restart());
        return agent;
    }

    /// <summary>Telefon (qorovul): asosiy desktop bergan bog'lash kodi bilan.</summary>
    public async Task<(HttpClient Phone, Guid DeviceId)> PairPhoneAsync(DesktopNode main, string name = "Qorovul-1")
    {
        var desktop = new HttpClient(Server.Server.CreateHandler()) { BaseAddress = Http.BaseAddress };
        desktop.DefaultRequestHeaders.Add(Api.ApiKeyHeader, main.Service.Settings.ApiKey);
        return await Server.PairAsync(desktop, main.InstallationId, name);
    }

    public ValueTask DisposeAsync()
    {
        foreach (var o in Enumerable.Reverse(_owned))
            o.Dispose();
        Server.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }
}

public sealed class ClientTopologyTests : IAsyncLifetime
{
    private readonly ClientTopology _t = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _t.DisposeAsync();

    /// <summary>
    /// 1-ssenariy: xodim desktop-1 da → server → ikkala terminalda (doimiy tabel raqami bilan); terminal-1 da tanish → agent →
    /// server → IKKALA desktopda bitta voqea (terminal qurilmasi bilan); telefon xodimni ko'radi, pul ma'lumotisiz.
    /// </summary>
    [Fact]
    public async Task Employee_added_on_one_desktop_reaches_both_terminals_and_a_terminal_tap_reaches_both_desktops()
    {
        var desktop1 = await _t.RegisterDesktopAsync();
        var desktop2 = await _t.JoinDesktopAsync(desktop1, "desktop-2");
        var agent1 = await _t.AddAgentAsync(desktop1, "agent-1", "DS-DEMO-0001", "192.0.2.10");
        var agent2 = await _t.AddAgentAsync(desktop1, "agent-2", "DS-DEMO-0002", "192.0.2.11");
        var (phone, _) = await _t.PairPhoneAsync(desktop1);
        desktop2.InstallationId.Should().Be(desktop1.InstallationId);

        // Xodim desktop-1 da → server
        await desktop1.Service.CreatePeriodAsync(new MonthKey(2026, 10));
        var olim = await desktop1.Service.CreateEmployeeAsync("Олим ака", 6_000_000, null, null);
        olim.TabelNo.Should().Be(1);
        await desktop1.SyncAsync();

        // → ikkala terminal
        foreach (var agent in new[] { agent1, agent2 })
        {
            var tick = await agent.TickAsync();
            tick.ServerError.Should().BeNull(agent.Name);
            agent.Terminal.Users.Should().ContainKey("1", $"{agent.Name}: xodim terminalga tabel raqami bilan yoziladi");
            agent.Terminal.Users["1"].Name.Should().Be("Олим ака");
        }

        // → desktop-2 (xodim, oklad'siz) va telefon (pul ma'lumoti yo'q)
        await desktop2.SyncAsync();
        desktop2.Service.Employees.Should().ContainSingle(e => e.Id == olim.Id).Which.MonthlySalary.Should().Be(0);
        var phoneEmployees = await phone.GetStringAsync(Api.Routes.Employees);
        phoneEmployees.Should().Contain("Олим ака").And.NotContain("6000000");

        // Terminal-1 da tanish → agent-1 → server
        var tap = _t.Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).AddMinutes(-3);
        agent1.Terminal.Events.Add((1, "1", tap));
        _t.Clock.Advance(TimeSpan.FromSeconds(10));
        var sent = await agent1.TickAsync();
        sent.ServerError.Should().BeNull();
        sent.EventsSent.Should().Be(1);

        // → ikkala desktop: bitta voqea, terminal qurilmasi bilan
        foreach (var desktop in new[] { desktop1, desktop2 })
        {
            await desktop.SyncAsync();
            var events = desktop.Service.AttendanceEvents.Where(e => e.EmployeeId == olim.Id && !e.IsVoided).ToList();
            events.Should().ContainSingle($"{desktop.Name}: tanish bir marta").Which.Should().Match<Oylik.Core.Domain.AttendanceEvent>(e =>
                e.DeviceId == agent1.TerminalDeviceId && e.OccurredAt.UtcTicks == tap.UtcTicks);
        }

        // Qayta sinxron — takror yo'q
        await agent1.TickAsync();
        await desktop1.SyncAsync();
        desktop1.Service.AttendanceEvents.Count(e => e.EmployeeId == olim.Id).Should().Be(1);
        var page = await desktop1.Client.GetEventsAsync(0);
        page.Events.Should().ContainSingle();
    }
}
