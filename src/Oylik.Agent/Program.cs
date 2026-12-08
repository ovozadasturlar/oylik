using System.Runtime.InteropServices;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Oylik.Agent.Resources;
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
// 0.3.4 A1: bitta kompyuterda bitta dvigatel va bitta tray (papkadan mustaqil — AgentLaunch.Plan); argumentsiz takror ishga tushirish
// ishlab turgan trayda «Sozlamalar…»ni ochadi. A2: serverga ulanmagan agent ishga tushganda Sozlamalar → Server o'zi ochiladi.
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
                return ServiceInstaller.Install(paths, MachineLocks.Instance, EngineMode());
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

            // A1: kompyuter bo'yicha qulflar (papkadan mustaqil) — ikkinchi dvigatel/tray ishlamaydi.
            using var plan = AgentLaunch.Plan(args, MachineLocks.Instance);
            var mode = plan.Mode;
            if (mode == LaunchMode.Quit)
            {
                Log.Information("Bu kompyuterda Oylik agent allaqachon ishlayapti — takror ({Args}) chiqdi", string.Join(' ', args));
                return 0;
            }
            if (mode == LaunchMode.Forward)
            {
                var opened = OpenSettingsInRunningTray();
                Log.Information("Bu kompyuterda Oylik agent allaqachon ishlayapti — {What}, chiqildi", opened ? "ishlab turgan trayda Sozlamalar ochildi" : "tray javob bermadi");
                if (!opened)
                    AlreadyRunning();
                return 0;
            }
            if (mode == LaunchMode.TrayRemote && EngineHome() is { } engineHome && !SamePath(engineHome, paths.Root))
            {
                // Dvigatel (xizmat) boshqa papka bilan ishlayapti — tray uning holati va sozlamasini ko'rsatsin.
                Log.Information("Dvigatel papkasi {Engine} — tray shu papka bilan ochiladi ({Own} emas)", engineHome, paths.Root);
                paths = new AppPaths(engineHome);
                pipeName = AgentPipe.NameFor(paths);
            }
            if (mode == LaunchMode.TrayRemote && !args.Contains("--tray"))
                Log.Information("Xizmat ishlayapti — bu jarayon faqat tray");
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
                var trayPaths = paths;
                RunTray(() => new TrayApp(trayPaths, store, feed, host: null, remote: true, openSettings: plan.OpenSettings, trayPipe: AgentPipe.TrayName), args);
                Log.Information("Tray yopildi (xizmat ishlayveradi)");
                return 0;
            }

            using var host = AgentHost.Build(paths, store, feed, args, windowsService: mode == LaunchMode.Service, mode.ToString(), AgentPipe.EngineName);
            var tray = mode == LaunchMode.Combined && Environment.UserInteractive && !isWindowsService;
            if (plan.ForwardSettings)
                _ = Task.Run(OpenSettingsInRunningTray); // tray boshqa jarayonda (xizmat to'xtagan, --tray qolgan)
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

    /// <summary>Dvigatelning kompyuter bo'yicha kanalidagi rejimi («Service»/«Combined»/«Headless»); javob bermasa — null.</summary>
    private static string? EngineMode() =>
        new AgentPipeClient(AgentPipe.EngineName).PingAsync(TimeSpan.FromMilliseconds(700)).GetAwaiter().GetResult()?.Mode;

    /// <summary>Ishlab turgan dvigatelning papkasi (kanal javob bersa).</summary>
    private static string? EngineHome() =>
        new AgentPipeClient(AgentPipe.EngineName).PingAsync(TimeSpan.FromMilliseconds(700)).GetAwaiter().GetResult()?.Home is { Length: > 0 } home && Directory.Exists(home)
            ? home
            : null;

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Ishlab turgan trayga «Sozlamalar…»; oyna oldinga chiqishi uchun unga fokus huquqi beriladi (foydalanuvchi aynan shu jarayonni ochdi).</summary>
    private static bool OpenSettingsInRunningTray()
    {
        var tray = new AgentPipeClient(AgentPipe.TrayName);
        if (OperatingSystem.IsWindows() && tray.PingAsync().GetAwaiter().GetResult() is { } ping)
            _ = AllowSetForegroundWindow(ping.Pid);
        return tray.OpenSettingsAsync().GetAwaiter().GetResult();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Tray javob bermadi (masalan, boshqa foydalanuvchi sessiyasida) — qisqa xabar (WinExe'da konsol yo'q).</summary>
    private static void AlreadyRunning()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
            return;
        _ = MessageBoxW(IntPtr.Zero, AgentStrings.AgentAlreadyRunning, AgentStrings.AgentTrayTitle, 0x40 /* MB_ICONINFORMATION */);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    /// <summary>Worker fon oqimlarida ishlaydi; asosiy (STA) oqimda — Avalonia tray. «Chiqish» yoki host to'xtashi ikkalasini yopadi.</summary>
    private static void RunWithTray(IHost host, AppPaths paths, AgentStore store, AgentStatusFeed feed, string[] args)
    {
        host.Start();
        try
        {
            RunTray(() => new TrayApp(paths, store, feed, host.Services.GetRequiredService<IHostApplicationLifetime>(), remote: false, trayPipe: AgentPipe.TrayName), args);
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
