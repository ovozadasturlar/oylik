using Microsoft.Extensions.Hosting;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using Serilog;

namespace Oylik.Agent;

/// <summary>
/// Host ichidagi fon xizmati: <see cref="AgentBridge"/> siklini (Bosqich 5 zanjir: Server ↔ Agent ↔ Terminal) service/konsol
/// to'xtaguncha aylantiradi. Baza — <see cref="AgentStore"/> (agent.db), tray «Sozlamalar» oynasi bilan bitta nusxa.
/// </summary>
public sealed class AgentWorker(AgentStore store, AgentStatusFeed feed) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var bridge = new AgentBridge(store, log: message => Log.Information("{Message}", message), serverDiscovery: new ServerDiscovery());
        bridge.StatusChanged += feed.Publish;
        feed.RefreshRequested += bridge.Wake; // tray «Sozlamalar» saqladi → darhol tick (yangi sozlama bilan)
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await bridge.InitializeAsync(stoppingToken);
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Baza vaqtincha band/buzilgan — biroz kutib qayta urinamiz.
                Log.Error(ex, "Agent bazasini ochib bo'lmadi: {Db}", store.DbPath);
                feed.Publish(feed.Current with { TerminalError = ex.Message }); // tray: «Ishga tushmoqda…» + xato matni
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
        await bridge.RunAsync(stoppingToken);
    }
}

/// <summary>Worker → tray: oxirgi holat (o'zgarmas surat) va o'zgarish hodisasi (worker oqimida chaqiriladi).</summary>
public sealed class AgentStatusFeed
{
    private AgentStatus _current = AgentStatus.Initial;
    private bool _reachable = true;

    public AgentStatus Current => Volatile.Read(ref _current);

    /// <summary>§4: tray alohida jarayonda — xizmat pipe'da javob beryaptimi (bitta jarayonda doim true).</summary>
    public bool ServiceReachable => Volatile.Read(ref _reachable);

    public event Action<AgentStatus>? Changed;

    /// <summary>Tray → worker: sozlama o'zgardi, darhol tick qil (<see cref="AgentBridge.Wake"/>; alohida jarayonda — pipe «wake»).</summary>
    public event Action? RefreshRequested;

    public void Publish(AgentStatus status) => Publish(status, reachable: true);

    public void Publish(AgentStatus status, bool reachable)
    {
        Volatile.Write(ref _current, status);
        Volatile.Write(ref _reachable, reachable);
        Changed?.Invoke(status);
    }

    public void RequestRefresh() => RefreshRequested?.Invoke();
}

/// <summary>Buyruq qatori: <c>--home &lt;papka&gt;</c>, <c>--no-tray</c>, <c>--service</c>, <c>--tray</c>, <c>--install-service</c>, <c>--uninstall-service</c>, <c>--snapshot</c>.</summary>
public static class AgentArgs
{
    public const string ServiceName = "OylikAgent";

    /// <summary>Tray ikonasi kerakmi (interaktiv sessiyada ham <c>--no-tray</c> bilan o'chiriladi).</summary>
    public static bool WantsTray(string[] args) => !args.Contains("--no-tray");

    public static string? HomeOf(string[] args) => ValueOf(args, "--home");

    /// <summary><c>--snapshot &lt;papka&gt;</c> — Sozlamalar oynasini PNG ga chizib chiqish (faqat tray rejimida).</summary>
    public static string? SnapshotOf(string[] args) => ValueOf(args, "--snapshot");

    private static string? ValueOf(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return null;
    }
}
