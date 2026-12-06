using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Data.Sqlite;
using Oylik.Contracts;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;

namespace Oylik.Server.Tests;

/// <summary>
/// Bosqich 5 (zanjir, uchidan-uchiga): haqiqiy server + SignalR hub + agent sikli (<see cref="AgentBridge.RunAsync"/>) + soxta
/// terminal. Desktop xodim qo'shadi → Nudge(Employees) → agent terminalga yozadi; desktop buyruq beradi → Nudge(Commands) →
/// agent darhol bajaradi → desktop natijani ko'radi. Agent sikli faqat turtki bilan uyg'onadi (poll 10 s / 5 s — zaxira).
/// Vaqt: kutishlar monoton (Stopwatch), chegara yuklama uchun keng; hub «Connected» bo'lgach server ulanishni guruhga keyin
/// qo'shadi — shu oynada turtki yo'qolishi mumkin, shuning uchun avval turtki yetib kelishi idempotent PUT bilan isbotlanadi.
/// </summary>
public sealed class AgentBridgeRealtimeTests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-bridge-rt-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHikTerminal _terminal = new();
    private AgentStore _store = null!;

    public async Task InitializeAsync()
    {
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

    /// <summary>Yuklamada (uchta test loyihasi parallel) ham yetadigan chegara; alohida — soniyalar. Kutish — hodisa bilan, poll emas.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    /// <summary>Agent sikli tick'larini hodisa (<see cref="AgentBridge.TickCompleted"/>) orqali kutadi — vaqt bo'yicha poll yo'q.</summary>
    private sealed class TickWaiter : IDisposable
    {
        private readonly AgentBridge _bridge;
        private readonly object _gate = new();
        private readonly List<(Func<AgentBridgeTick, bool> Match, TaskCompletionSource<AgentBridgeTick> Tcs)> _waiters = [];

        public TickWaiter(AgentBridge bridge)
        {
            _bridge = bridge;
            bridge.TickCompleted += OnTick;
        }

        private void OnTick(AgentBridgeTick tick)
        {
            lock (_gate)
            {
                foreach (var (match, tcs) in _waiters.ToList())
                    if (match(tick))
                    {
                        _waiters.Remove((match, tcs));
                        tcs.TrySetResult(tick);
                    }
            }
        }

        /// <summary>Keyingi mos tick (shu chaqiruvdan KEYIN tugaganlar orasida); <paramref name="timeout"/> — null = tugamadi.</summary>
        public async Task<AgentBridgeTick?> NextAsync(Func<AgentBridgeTick, bool> match, TimeSpan timeout)
        {
            var tcs = new TaskCompletionSource<AgentBridgeTick>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
                _waiters.Add((match, tcs));
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout));
            if (done == tcs.Task)
                return await tcs.Task;
            lock (_gate)
                _waiters.RemoveAll(w => w.Tcs == tcs);
            return null;
        }

        public void Dispose() => _bridge.TickCompleted -= OnTick;
    }

    /// <summary>Hub «Connected» holatini hodisa bilan kutadi.</summary>
    private static async Task WaitConnectedAsync(RealtimeChannel realtime, string because)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnState(RealtimeState _, RealtimeState to)
        {
            if (to == RealtimeState.Connected)
                tcs.TrySetResult();
        }
        realtime.StateChanged += OnState;
        try
        {
            if (realtime.State == RealtimeState.Connected)
                return;
            (await Task.WhenAny(tcs.Task, Task.Delay(Budget))).Should().Be(tcs.Task, because);
        }
        finally
        {
            realtime.StateChanged -= OnState;
        }
    }

    [Fact]
    public async Task Desktop_command_and_employee_change_reach_the_terminal_through_the_hub()
    {
        var (main, installationId) = await _server.RegisterAsync();
        var olim = TestServer.Employee("Олим ака") with { TabelNo = "1" };
        await TestServer.PutEmployeesAsync(main, olim);
        var mainKey = main.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).First();
        var url = _server.CreateClient().BaseAddress!.ToString();
        var desktop = new ServerClient(url, mainKey, _server.CreateClient());

        // Agent: JOIN (Kind=Agent) + terminal — tray «Sozlamalar» mantig'i orqali.
        var model = new AgentSettingsModel(_store, _server.Clock, serverHttp: _ => _server.CreateClient(),
            terminalClientFactory: (u, p) => new HikTerminalClient(u, "admin", p, new HttpClient(_terminal)));
        var code = (await desktop.CreateJoinCodeAsync(installationId)).Code;
        (await model.JoinAsync(null, url, installationId.ToString(), code)).Ok.Should().BeTrue();
        (await model.SaveTerminalAsync("192.0.2.10", "pass", enabled: true, requireConfirm: false)).Ok.Should().BeTrue();

        using var bridge = new AgentBridge(_store, _server.Clock, serverHttp: _ => _server.CreateClient(),
            terminalFactory: (u, p) => new HikTerminalClient(u, "admin", p, new HttpClient(_terminal)),
            discover: (_, _, _) => Task.FromResult<string?>(null),
            realtime: new RealtimeChannel(_ => _server.Server.CreateHandler(), HttpTransportType.LongPolling));
        using var ticks = new TickWaiter(bridge);
        using var cts = new CancellationTokenSource();
        var loop = bridge.RunAsync(cts.Token);

        // Birinchi tick: xodim terminalga; keyin hub ochiladi (soxta soat qotgan — sikl faqat turtki/uyg'otish bilan aylanadi).
        var first = await ticks.NextAsync(t => t.EmployeesWritten >= 1 || _terminal.Users.ContainsKey("1"), Budget);
        first.Should().NotBeNull("birinchi tick xodimni terminalga yozadi");
        _terminal.Users.Should().ContainKey("1");
        await WaitConnectedAsync(bridge.Realtime, "server javob berdi — hub ochiladi");
        bridge.Status.ServerConfigured.Should().BeTrue();

        // Desktop: yangi xodim → Nudge(Employees) → agent terminalga yozadi. Hub «Connected» bo'lgach server ulanishni guruhga keyin
        // qo'shadi — shu oynada turtki yo'qolishi mumkin: PUT idempotent — tick kelmasa 2 s dan keyin qayta yuboriladi (chegara 30 s).
        var sanjar = TestServer.Employee("Санжар") with { TabelNo = "2" };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await TestServer.PutEmployeesAsync(main, sanjar);
            if (_terminal.Users.ContainsKey("2") || await ticks.NextAsync(_ => _terminal.Users.ContainsKey("2"), TimeSpan.FromSeconds(2)) is not null)
                break;
            sw.Elapsed.Should().BeLessThan(Budget, "turtki orqali xodim terminalga yoziladi");
        }
        _terminal.Users["2"].Name.Should().Be("Санжар");

        // Desktop: buyruq → Nudge(Commands) → agent uyg'onadi, bajaradi, natija → desktop. Guruh a'zoligi yuqorida isbotlangan —
        // turtki yo'qolmaydi; tick tugashi (natija yuborilgan, holat hisoboti ham shu tick'da) hodisa bilan kutiladi.
        var cmd = await desktop.CreateCommandAsync(new CreateTerminalCommandRequest(TerminalCommandType.SetMode,
            PayloadBase64: Convert.ToBase64String("true"u8.ToArray())));
        var ran = await ticks.NextAsync(t => t.CommandsRun >= 1, Budget);
        ran.Should().NotBeNull("turtki orqali buyruq darhol bajariladi");
        (await desktop.GetCommandsAsync()).Should().Contain(c => c.Id == cmd.Id && c.Status == TerminalCommandStatus.Done);
        _terminal.AttendanceMode.Should().Be("manual");
        _store.Config.ActiveTerminal!.Mode.Should().Be(TerminalMode.Button, "rejim agent.json ga yozildi");
        ran!.StatusReported.Should().BeTrue("rejim o'zgardi — holat shu tick'da");

        // Desktop: xodimni o'chirish buyrug'i → terminaldan o'chadi.
        var del = await desktop.CreateCommandAsync(new CreateTerminalCommandRequest(TerminalCommandType.DeleteUser, olim.Id));
        (await ticks.NextAsync(t => t.CommandsRun >= 1, Budget)).Should().NotBeNull("o'chirish buyrug'i");
        (await desktop.GetCommandsAsync()).Should().Contain(c => c.Id == del.Id && c.Status == TerminalCommandStatus.Done);
        _terminal.Users.Should().NotContainKey("1");

        // Terminal holati desktopda (SetMode tick'ida yuborilgan).
        var statuses = await desktop.GetTerminalStatusAsync();
        statuses.Should().ContainSingle().Which.Online.Should().BeTrue();
        statuses[0].AgentId.Should().Be(_store.State.AgentId);
        statuses[0].RequireConfirm.Should().BeTrue("SetMode'dan keyin holat darhol yangilandi");

        cts.Cancel();
        await loop;
    }
}
