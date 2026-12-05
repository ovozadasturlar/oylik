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

    /// <summary>Yuklamada (uchta test loyihasi parallel) ham yetadigan chegara; alohida — soniyalar.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string because)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            sw.Elapsed.Should().BeLessThan(Budget, because);
            await Task.Delay(50);
        }
    }

    /// <summary><paramref name="condition"/> bajarilguncha <paramref name="action"/> har <paramref name="every"/> da takrorlanadi (idempotent amal).</summary>
    private static async Task RepeatUntilAsync(Func<Task> action, Func<bool> condition, TimeSpan every, string because)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await action();
            var round = System.Diagnostics.Stopwatch.StartNew();
            while (round.Elapsed < every)
            {
                if (condition())
                    return;
                await Task.Delay(50);
            }
            sw.Elapsed.Should().BeLessThan(Budget, because);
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
        using var cts = new CancellationTokenSource();
        var loop = bridge.RunAsync(cts.Token);

        await WaitUntilAsync(() => Task.FromResult(_terminal.Users.ContainsKey("1")), "birinchi tick xodimni terminalga yozadi");
        await WaitUntilAsync(() => Task.FromResult(bridge.Realtime.State == RealtimeState.Connected), "server javob berdi — hub ochiladi");
        bridge.Status.ServerConfigured.Should().BeTrue();

        // Desktop: yangi xodim → Nudge(Employees) → agent terminalga yozadi. PUT idempotent — guruhga qo'shilish oynasida
        // turtki yo'qolsa qayta yuboriladi; terminalda ko'ringach turtki yo'li ishlayotgani isbotlangan (keyin buyruqlar).
        var sanjar = TestServer.Employee("Санжар") with { TabelNo = "2" };
        await RepeatUntilAsync(() => TestServer.PutEmployeesAsync(main, sanjar), () => _terminal.Users.ContainsKey("2"),
            TimeSpan.FromSeconds(2), "turtki orqali xodim terminalga yoziladi");
        _terminal.Users["2"].Name.Should().Be("Санжар");

        // Desktop: buyruq → Nudge(Commands) → agent uyg'onadi, bajaradi, natija → desktop.
        var cmd = await desktop.CreateCommandAsync(new CreateTerminalCommandRequest(TerminalCommandType.SetMode,
            PayloadBase64: Convert.ToBase64String("true"u8.ToArray())));
        await WaitUntilAsync(async () => (await desktop.GetCommandsAsync()).Any(c => c.Id == cmd.Id && c.Status == TerminalCommandStatus.Done),
            "turtki orqali buyruq darhol bajariladi");
        _terminal.AttendanceMode.Should().Be("manual");
        _store.Config.ActiveTerminal!.Mode.Should().Be(TerminalMode.Button, "rejim agent.json ga yozildi");

        // Desktop: xodimni o'chirish buyrug'i → terminaldan o'chadi.
        var del = await desktop.CreateCommandAsync(new CreateTerminalCommandRequest(TerminalCommandType.DeleteUser, olim.Id));
        await WaitUntilAsync(async () => (await desktop.GetCommandsAsync()).Any(c => c.Id == del.Id && c.Status == TerminalCommandStatus.Done), "o'chirish buyrug'i");
        _terminal.Users.Should().NotContainKey("1");

        // Terminal holati desktopda.
        var statuses = await desktop.GetTerminalStatusAsync();
        statuses.Should().ContainSingle().Which.Online.Should().BeTrue();
        statuses[0].AgentId.Should().Be(_store.State.AgentId);
        statuses[0].RequireConfirm.Should().BeTrue("SetMode'dan keyin holat darhol yangilandi");

        cts.Cancel();
        await loop;
    }
}
