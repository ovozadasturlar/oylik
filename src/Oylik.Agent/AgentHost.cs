using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Oylik.Data;
using Oylik.Data.Agent;
using Serilog;

namespace Oylik.Agent;

/// <summary>Jarayon rejimi (Bosqich 8 §4).</summary>
public enum LaunchMode
{
    /// <summary>Argumentsiz, xizmat yo'q: worker + tray bitta jarayonda (eskidek — mijozdagi yorliq buzilmasin).</summary>
    Combined,
    /// <summary><c>--no-tray</c>: faqat worker (konsol/Startup, ikonasiz).</summary>
    Headless,
    /// <summary><c>--service</c>: Windows xizmati — worker + pipe serveri, UI yo'q.</summary>
    Service,
    /// <summary><c>--tray</c> yoki xizmat/boshqa worker allaqachon ishlayotganda: faqat tray, holat pipe orqali.</summary>
    TrayRemote,
}

public static class AgentLaunch
{
    /// <summary>
    /// Qaror: aniq bayroq (<c>--service</c>/<c>--tray</c>/<c>--no-tray</c>) ustun; argumentsiz — xizmat pipe'da javob bersa yoki shu
    /// baza uchun worker (mutex) band bo'lsa — faqat tray («xizmat ishlayapti»), aks holda eskidek bitta jarayon.
    /// </summary>
    public static LaunchMode Decide(string[] args, bool pipeReachable, bool workerLockFree)
    {
        if (args.Contains("--service"))
            return LaunchMode.Service;
        if (args.Contains("--tray"))
            return LaunchMode.TrayRemote;
        if (pipeReachable || !workerLockFree)
            return LaunchMode.TrayRemote;
        return args.Contains("--no-tray") ? LaunchMode.Headless : LaunchMode.Combined;
    }
}

/// <summary>Worker + pipe serveri bo'lgan Host (xizmat, headless va birlashgan rejimlar uchun bir xil).</summary>
public static class AgentHost
{
    public static IHost Build(AppPaths paths, AgentStore store, AgentStatusFeed feed, string[] args, bool windowsService, string mode)
    {
        var builder = Host.CreateApplicationBuilder(args.Where(a => a is not ("--service" or "--tray" or "--no-tray")).ToArray());
        if (windowsService)
            builder.Services.AddWindowsService(o => o.ServiceName = AgentArgs.ServiceName);
        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(Log.Logger);
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(feed);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new AgentPipeOptions(AgentPipe.NameFor(paths), mode));
        builder.Services.AddHostedService<AgentWorker>();
        builder.Services.AddHostedService<AgentPipeHostedService>();
        return builder.Build();
    }
}

public sealed record AgentPipeOptions(string Name, string Mode);

/// <summary>Xizmat/worker tomonidagi pipe serveri: holat surati va «wake» (tray saqladi → darhol tick).</summary>
public sealed class AgentPipeHostedService(AgentStatusFeed feed, AgentPipeOptions options) : IHostedService
{
    private AgentPipeServer? _server;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _server = new AgentPipeServer(options.Name, () => feed.Current, feed.RequestRefresh, options.Mode, m => Log.Information("{Message}", m));
        _server.Start();
        Log.Information("Agent kanali ochildi: {Pipe}", options.Name);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _server?.Dispose();
        _server = null;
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

    public static int Install(AppPaths paths)
    {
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
