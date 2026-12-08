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

/// <summary>
/// A2: ishga tushishda «Sozlamalar…» oynasini ochish qarori (bir marta). So'ralgan bo'lsa (takror ishga tushirish) — darhol. Aks holda
/// dvigatelning birinchi holatini kutadi (<see cref="AgentStatus.UpdatedAt"/> bor — sozlama yuklangan, tick bo'lgan) va faqat serverga
/// ulanmagan bo'lsa ochadi. Trayning o'z <see cref="AgentStore"/>'idan o'qilmaydi: birlashgan rejimda agent.json fon oqimida
/// (worker → bridge.InitializeAsync) yuklanadi, tray-only jarayonda esa umuman ochilmaydi — yuklanmagan bo'sh sozlama ulangan agentni
/// ham «ulanmagan» ko'rsatib, har ishga tushishda (Startup — har Windows yonganda) oynani ochardi. Xizmat javob bermasa holat kelmaydi —
/// oyna ochilmaydi (bilmasdan ochmaymiz).
/// </summary>
/// <param name="open">UI'da oynani ochadi; argument — so'ralganmi (true) yoki agent ulanmaganmi (false).</param>
public sealed class SettingsOnStart : IDisposable
{
    private readonly AgentStatusFeed _feed;
    private readonly Action<bool> _open;
    private int _decided;

    public SettingsOnStart(AgentStatusFeed feed, bool requested, Action<bool> open)
    {
        _feed = feed;
        _open = open;
        if (requested)
        {
            Interlocked.Exchange(ref _decided, 1);
            open(true);
            return;
        }
        feed.Changed += OnChanged;
        OnChanged(feed.Current); // holat obunadan oldin kelgan bo'lishi mumkin
    }

    /// <summary>true/false — qaror (ochilsinmi); null — dvigatel hali holat bermagan (sozlama yuklanmagan), kutiladi.</summary>
    public static bool? Decide(AgentStatus status) => status.UpdatedAt is null ? null : !status.ServerConfigured;

    private void OnChanged(AgentStatus status)
    {
        if (Decide(status) is not { } open || Interlocked.Exchange(ref _decided, 1) != 0)
            return;
        _feed.Changed -= OnChanged;
        if (open)
            _open(false);
    }

    public void Dispose() => _feed.Changed -= OnChanged;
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
