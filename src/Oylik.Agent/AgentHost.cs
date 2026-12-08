using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Oylik.Data;
using Oylik.Agent.Resources;
using Oylik.Data.Agent;
using Serilog;

namespace Oylik.Agent;

/// <summary>Jarayon rejimi (Bosqich 8 §4; 0.3.4 A1 — bitta kompyuterda bitta dvigatel va bitta tray).</summary>
public enum LaunchMode
{
    /// <summary>Argumentsiz, xizmat yo'q: worker + tray bitta jarayonda (eskidek — mijozdagi yorliq buzilmasin).</summary>
    Combined,
    /// <summary><c>--no-tray</c>: faqat worker (konsol/Startup, ikonasiz).</summary>
    Headless,
    /// <summary><c>--service</c>: Windows xizmati — worker + pipe serveri, UI yo'q.</summary>
    Service,
    /// <summary><c>--tray</c> yoki dvigatel (xizmat/<c>--no-tray</c>) allaqachon ishlayotganda: faqat tray, holat pipe orqali.</summary>
    TrayRemote,
    /// <summary>Argumentsiz, lekin dvigatel ham, tray ham bor: ishlab turgan trayga «Sozlamalar…» buyrug'i va chiqish.</summary>
    Forward,
    /// <summary>Aniq bayroq bilan takror (<c>--service</c>/<c>--no-tray</c>/<c>--tray</c>, masalan Startup): jim chiqish (log).</summary>
    Quit,
}

/// <summary>Qaror va olingan qulflar (jarayon tugaguncha ushlab turiladi).</summary>
/// <param name="OpenSettings">O'z trayida darhol «Sozlamalar…» (argumentsiz ishga tushirildi, dvigatel boshqa jarayonda).</param>
/// <param name="ForwardSettings">Dvigatel shu jarayonda, tray boshqa jarayonda: unga «Sozlamalar…» buyrug'i.</param>
public sealed record LaunchPlan(LaunchMode Mode, IDisposable? EngineLock = null, IDisposable? TrayLock = null, bool OpenSettings = false,
    bool ForwardSettings = false) : IDisposable
{
    public void Dispose()
    {
        TrayLock?.Dispose();
        EngineLock?.Dispose();
    }
}

public static class AgentLaunch
{
    /// <summary>
    /// 0.3.4 A1: kompyuter bo'yicha qulflar (<see cref="MachineLocks"/>, papkadan mustaqil) — avval dvigatel, keyin tray (tartib bir xil:
    /// ikki jarayon bir vaqtda ishga tushsa ham biri dvigatel, biri tray bo'ladi, ikki dvigatel bo'lmaydi).
    /// <list type="bullet">
    /// <item><c>--service</c> / <c>--no-tray</c> — dvigatel bo'sh bo'lsa ishlaydi, aks holda jim chiqadi;</item>
    /// <item><c>--tray</c> — tray bo'sh bo'lsa faqat tray, aks holda jim chiqadi (Startup takrori oyna ochmasin);</item>
    /// <item>argumentsiz: ikkalasi bo'sh — eskidek bitta jarayon; dvigatel band (xizmat), tray bo'sh — faqat tray va «Sozlamalar…» ochiladi;
    /// dvigatel bo'sh, tray band (xizmat to'xtagan, <c>--tray</c> qolgan) — ikonasiz dvigatel va trayga «Sozlamalar…»; ikkalasi band —
    /// ishlab turgan trayga «Sozlamalar…» va chiqish.</item>
    /// </list>
    /// </summary>
    public static LaunchPlan Plan(string[] args, IInstanceLocks locks)
    {
        if (args.Contains("--service") || args.Contains("--no-tray"))
        {
            var engine = locks.TryAcquire(MachineLocks.Engine);
            return engine is null ? new(LaunchMode.Quit) : new(args.Contains("--service") ? LaunchMode.Service : LaunchMode.Headless, engine);
        }
        if (args.Contains("--tray"))
            return locks.TryAcquire(MachineLocks.Tray) is { } trayOnly ? new(LaunchMode.TrayRemote, TrayLock: trayOnly) : new(LaunchMode.Quit);

        var engineLock = locks.TryAcquire(MachineLocks.Engine);
        var trayLock = locks.TryAcquire(MachineLocks.Tray);
        return (engineLock, trayLock) switch
        {
            ({ }, { }) => new(LaunchMode.Combined, engineLock, trayLock),
            (null, { }) => new(LaunchMode.TrayRemote, TrayLock: trayLock, OpenSettings: true),
            ({ }, null) => new(LaunchMode.Headless, engineLock, ForwardSettings: true),
            _ => new(LaunchMode.Forward),
        };
    }
}

/// <summary>Worker + pipe serveri bo'lgan Host (xizmat, headless va birlashgan rejimlar uchun bir xil).</summary>
public static class AgentHost
{
    /// <param name="machineName">Dvigatelning kompyuter bo'yicha kanali (<see cref="AgentPipe.EngineName"/>); testlarda null — haqiqiy agent bilan to'qnashmasin.</param>
    public static IHost Build(AppPaths paths, AgentStore store, AgentStatusFeed feed, string[] args, bool windowsService, string mode, string? machineName = null)
    {
        var builder = Host.CreateApplicationBuilder(args.Where(a => a is not ("--service" or "--tray" or "--no-tray")).ToArray());
        if (windowsService)
            builder.Services.AddWindowsService(o => o.ServiceName = AgentArgs.ServiceName);
        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(Log.Logger);
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(feed);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new AgentPipeOptions(AgentPipe.NameFor(paths), mode, paths.Root, machineName));
        builder.Services.AddHostedService<AgentWorker>();
        builder.Services.AddHostedService<AgentPipeHostedService>();
        return builder.Build();
    }
}

/// <param name="MachineName">Qo'shimcha kompyuter bo'yicha kanal (<see cref="AgentPipe.EngineName"/>) — null bo'lsa ochilmaydi.</param>
public sealed record AgentPipeOptions(string Name, string Mode, string? Home = null, string? MachineName = null);

/// <summary>Xizmat/worker tomonidagi pipe serveri: holat surati va «wake» (tray saqladi → darhol tick); <c>ping</c> papkani aytadi.</summary>
public sealed class AgentPipeHostedService(AgentStatusFeed feed, AgentPipeOptions options) : IHostedService
{
    private readonly List<AgentPipeServer> _servers = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var name in new[] { options.Name, options.MachineName }.OfType<string>())
        {
            var server = new AgentPipeServer(name, () => feed.Current, feed.RequestRefresh, options.Mode, m => Log.Information("{Message}", m), home: options.Home);
            server.Start();
            _servers.Add(server);
            Log.Information("Agent kanali ochildi: {Pipe}", name);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var server in _servers)
            server.Dispose();
        _servers.Clear();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Tray (alohida jarayon) tomoni: xizmatdan holatni davriy so'rab <see cref="AgentStatusFeed"/> ga beradi; Sozlamalar saqlagach
/// (<see cref="AgentStatusFeed.RefreshRequested"/>) xizmatga «wake» yuboradi. Xizmat javob bermasa — <see cref="AgentStatusFeed.ServiceReachable"/> false.
/// </summary>
public sealed class AgentPipeFeed(string pipeName, AgentStatusFeed feed) : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly AgentPipeClient _client = new(pipeName);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public void Start()
    {
        feed.RefreshRequested += OnRefreshRequested;
        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    private void OnRefreshRequested() => _ = _client.WakeAsync();

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var status = await _client.GetStatusAsync(ct: ct);
            if (status is not null)
                feed.Publish(status, reachable: true);
            else
                feed.Publish(feed.Current, reachable: false);
            try { await Task.Delay(PollInterval, ct); } catch (OperationCanceledException) { return; }
        }
    }

    public void Dispose()
    {
        feed.RefreshRequested -= OnRefreshRequested;
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _cts.Dispose();
    }
}

/// <summary>
/// <c>--install-service</c> / <c>--uninstall-service</c> (Admin): «Oylik Agent» Windows xizmati — <c>Oylik.Agent.exe --service --home &lt;papka&gt;</c>,
/// avtomatik start, LocalSystem (sirlar DPAPI LocalMachine — xizmat ham, tray ham o'qiydi), yiqilsa qayta ishga tushadi. sc.exe orqali.
/// </summary>
public static class ServiceInstaller
{
    public const string DisplayName = "Oylik Agent";

    /// <summary>
    /// A1: dvigatel qulfi band, lekin xizmat emas (birlashgan/<c>--no-tray</c> agent; kanal javob bermasa ham) — xizmat o'rnatilsa ikkinchi
    /// dvigatel ishga tushmay chiqib ketardi, foydalanuvchi esa sababini bilmasdi.
    /// </summary>
    public static bool StandaloneRunning(IInstanceLocks locks, string? engineMode) =>
        locks.IsHeld(MachineLocks.Engine) && engineMode != nameof(LaunchMode.Service);

    public static int Install(AppPaths paths, IInstanceLocks locks, string? engineMode)
    {
        if (StandaloneRunning(locks, engineMode))
            return Fail(AgentStrings.AgentStandaloneRunningInstall);
        if (!IsAdministrator(out var why))
            return Fail(why);
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("exe yo'li topilmadi");
        var home = Path.GetFullPath(paths.Root);
        var binPath = $"\"{exe}\" --service --home \"{home}\"";
        var steps = new (string Step, string[] Args)[]
        {
            ("create", ["create", AgentArgs.ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", DisplayName, "obj=", "LocalSystem"]),
            ("description", ["description", AgentArgs.ServiceName, "Oylik — Face ID terminal agenti (terminal ↔ server). Sozlama: " + Path.Combine(home, AgentConfigFile.FileName)]),
            ("failure", ["failure", AgentArgs.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/30000/restart/60000"]),
            ("start", ["start", AgentArgs.ServiceName]),
        };
        foreach (var (step, args) in steps)
        {
            var (code, output) = Sc(args);
            if (code != 0 && !(step == "start" && output.Contains("1056", StringComparison.Ordinal))) // 1056 — allaqachon ishlayapti
                return Fail($"sc {step} xato ({code}): {output.Trim()}");
        }
        Say($"«{DisplayName}» xizmati o'rnatildi va ishga tushdi: {binPath}. Tray uchun Startup'ga: \"{exe}\" --tray --home \"{home}\"");
        return 0;
    }

    public static int Uninstall()
    {
        if (!IsAdministrator(out var why))
            return Fail(why);
        Sc(["stop", AgentArgs.ServiceName]); // ishlamayotgan bo'lsa ham davom
        var (code, output) = Sc(["delete", AgentArgs.ServiceName]);
        if (code != 0 && !output.Contains("1060", StringComparison.Ordinal)) // 1060 — mavjud emas
            return Fail($"sc delete xato ({code}): {output.Trim()}");
        Say($"«{DisplayName}» xizmati o'chirildi.");
        return 0;
    }

    private static (int Code, string Output) Sc(string[] args)
    {
        var psi = new ProcessStartInfo("sc.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        Log.Information("sc {Args} → {Code}: {Output}", string.Join(' ', args.Take(2)), p.ExitCode, output.Trim());
        return (p.ExitCode, output);
    }

    private static bool IsAdministrator(out string why)
    {
        why = "";
        if (!OperatingSystem.IsWindows())
        {
            why = "Windows xizmati faqat Windows'da";
            return false;
        }
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return true;
        why = "Administrator huquqi kerak — PowerShell/CMD ni «administrator sifatida» oching";
        return false;
    }

    private static int Fail(string message)
    {
        Log.Error("{Message}", message);
        Say(message);
        return 2;
    }

    /// <summary>WinExe'da konsol yo'q — ota jarayon konsoliga ulanib yoziladi (PowerShell'dan chaqirilganda ko'rinadi).</summary>
    private static void Say(string message)
    {
        if (OperatingSystem.IsWindows())
            AttachConsole(-1);
        try
        {
            Console.Error.WriteLine(message);
        }
        catch (IOException) { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);
}
