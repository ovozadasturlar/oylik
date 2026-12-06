using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Oylik.Data;
using Oylik.Data.Agent;
using Serilog;

namespace Oylik.Agent;

// Oylik.Agent — fon jarayoni (Bosqich 5 zanjir): Server ↔ Agent ↔ Terminal. O'z bazasi <home>\agent.db, sozlama <home>\agent.json.
// Ishga tushirish (docs/agent.md):
//   Oylik.Agent.exe [--home <papka>]            — eskidek: worker + tray bitta jarayonda; xizmat ishlayotgan bo'lsa — faqat tray
//   Oylik.Agent.exe --service [--home <papka>]  — Windows xizmati (login'siz), UI yo'q; tray bilan named pipe orqali
//   Oylik.Agent.exe --tray [--home <papka>]     — faqat tray (Startup'ga), holat xizmatdan
//   Oylik.Agent.exe --no-tray                   — faqat worker (konsol)
//   Oylik.Agent.exe --install-service | --uninstall-service [--home <papka>]  — Admin
//   Oylik.Agent.exe --snapshot <papka>          — Sozlamalar oynasini 3 tilda PNG ga chizadi va chiqadi (UI tekshiruvi)
// Papka berilmasa: OYLIK_HOME, bo'lmasa %LOCALAPPDATA%\Oylik.
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var paths = AgentArgs.HomeOf(args) is { } home ? new AppPaths(home) : AppPaths.Default;
        paths.EnsureCreated();

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(paths.Logs, "agent-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14, shared: true) // xizmat + tray bitta faylga
            .CreateLogger();

        try
        {
            if (args.Contains("--install-service"))
                return ServiceInstaller.Install(paths);
            if (args.Contains("--uninstall-service"))
                return ServiceInstaller.Uninstall();

            var pipeName = AgentPipe.NameFor(paths);
            var isWindowsService = WindowsServiceHelpers.IsWindowsService();
            if (isWindowsService && !args.Contains("--service"))
                args = [.. args, "--service"]; // sc.exe binPath'da bayroq tushib qolgan bo'lsa ham

            // Snapshot — faqat UI (worker yo'q, lock yo'q).
            if (AgentArgs.SnapshotOf(args) is not null)
            {
                using var snapshotStore = new AgentStore(paths, m => Log.Information("{Message}", m));
                RunTray(() => new TrayApp(paths, snapshotStore, new AgentStatusFeed(), host: null, remote: false), args);
                return 0;
            }

            var pipeReachable = !args.Contains("--service") && !args.Contains("--tray") && new AgentPipeClient(pipeName).IsReachableAsync(TimeSpan.FromMilliseconds(700)).GetAwaiter().GetResult();
            AgentLock? agentLock = null;
            var wantsWorker = args.Contains("--service") || (!args.Contains("--tray") && !pipeReachable);
            if (wantsWorker)
                agentLock = AgentLock.TryAcquire(paths); // terminalni faqat bitta jarayon so'raydi
            var mode = AgentLaunch.Decide(args, pipeReachable, workerLockFree: agentLock is not null || !wantsWorker);
            using var _ = agentLock;

            if (mode == LaunchMode.Service && agentLock is null)
            {
                Log.Warning("Shu baza uchun boshqa agent ishlayapti ({Db}) — xizmat chiqdi", paths.Database);
                return 0;
            }
            if (mode == LaunchMode.TrayRemote && !args.Contains("--tray"))
                Log.Information(pipeReachable ? "Xizmat ishlayapti — bu jarayon faqat tray" : "Shu baza uchun boshqa agent ishlayapti — bu jarayon faqat tray ({Db})", paths.Database);
            Log.Information("Oylik.Agent ishga tushdi: {Db}, rejim: {Mode}, kanal: {Pipe}", AgentStore.PathOf(paths), mode, pipeName);

            var feed = new AgentStatusFeed();
            using var store = new AgentStore(paths, m => Log.Information("{Message}", m)); // worker va Sozlamalar oynasi bitta nusxa (tray-only: fayllar/baza orqali)
            if (mode == LaunchMode.TrayRemote)
            {
                if (!Environment.UserInteractive)
                {
                    Log.Warning("Interaktiv sessiya yo'q — tray ochilmaydi, chiqildi");
                    return 0;
                }
                using var remoteFeed = new AgentPipeFeed(pipeName, feed);
                remoteFeed.Start();
                RunTray(() => new TrayApp(paths, store, feed, host: null, remote: true), args);
                Log.Information("Tray yopildi (xizmat ishlayveradi)");
                return 0;
            }

            using var host = AgentHost.Build(paths, store, feed, args, windowsService: mode == LaunchMode.Service, mode.ToString());
            var tray = mode == LaunchMode.Combined && Environment.UserInteractive && !isWindowsService;
            if (tray)
                RunWithTray(host, paths, store, feed, args);
            else
                host.Run();

            Log.Information("Oylik.Agent to'xtadi");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Oylik.Agent yiqildi");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    /// <summary>Worker fon oqimlarida ishlaydi; asosiy (STA) oqimda — Avalonia tray. «Chiqish» yoki host to'xtashi ikkalasini yopadi.</summary>
    private static void RunWithTray(IHost host, AppPaths paths, AgentStore store, AgentStatusFeed feed, string[] args)
    {
        host.Start();
        try
        {
            RunTray(() => new TrayApp(paths, store, feed, host.Services.GetRequiredService<IHostApplicationLifetime>(), remote: false), args);
        }
        catch (Exception ex)
        {
            // Tray ochilmadi (masalan, grafik sessiya yo'q) — agent baribir headless ishlayveradi.
            Log.Error(ex, "Tray ikonasini ochib bo'lmadi — headless rejimda davom etiladi");
            host.WaitForShutdown();
            return;
        }
        host.StopAsync().GetAwaiter().GetResult();
    }

    /// <summary>Application faqat AppBuilder ichida yaratiladi — platforma (Win32 dispatcher) undan oldin sozlanadi; aks holda MainLoop PlatformNotSupported.</summary>
    private static void RunTray(Func<TrayApp> app, string[] args) =>
        AppBuilder.Configure(app)
            .UsePlatformDetect()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
}
