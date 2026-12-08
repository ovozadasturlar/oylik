using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.DemoServer;

/// <summary>
/// Dasturchi vositasi (B2): Oylik.Server'ni jarayon ichida 127.0.0.1 da ishga tushiradi (vaqtinchalik SQLite, tasodifiy ro'yxat kaliti),
/// o'rnatma ochadi va vaqtinchalik <c>OYLIK_HOME</c> ga <c>server.json</c> yozadi. Ma'lumot — faqat sintetik.
///
///   dotnet run --project tools/Oylik.DemoServer -- [--seed docs/sample.xlsx] [--now &lt;vaqt&gt;] --snapshot &lt;papka&gt; [--lang ru] [--theme dark] [--exe &lt;Oylik.exe&gt;]
///       --seed: Iyul–Oktabr demo oylik v2 API orqali (<see cref="DemoSeed"/>).
///       --now 2026-10-13T10:30+05:00: server soati shu paytdan yuradi (Oktabr — ochiq oy va davomat «bugun»i).
///       Oylik.exe ni v2 snapshot rejimida ishga tushiradi (parol muhit o'zgaruvchisida), tugagach chiqadi.
///   dotnet run --project tools/Oylik.DemoServer -- --setup --snapshot &lt;papka&gt; [--lang ru]
///       Yangi o'rnatish ekrani (bo'sh OYLIK_HOME): «Tekshirish», ro'yxatdan o'tish, bir martalik parol — V2-Setup*.png.
///   dotnet run --project tools/Oylik.DemoServer -- [--port 5099]
///       Server ishlab turadi (qo'lda/video): OYLIK_HOME va login/parol konsolga chiqadi; Enter — to'xtatish.
/// </summary>
public static class DemoServerTool
{
    public static async Task<int> Main(string[] args)
    {
        var port = int.TryParse(Arg(args, "--port"), out var p) ? p : 5099;
        var work = Path.Combine(Path.GetTempPath(), "oylik-demo-" + Guid.NewGuid().ToString("N"));
        var home = new ClientHome(Path.Combine(work, "home"));
        Directory.CreateDirectory(work);
        var registrationKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        // Test loyihasi emas — WebApplicationFactory server papkasini o'zi topmaydi
        Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_OYLIK_SERVER", Path.Combine(Repo(), "src", "Oylik.Server"));
        // --now: server soati shu paytdan yuradi (namuna oylariga mos «bugun»; snapshot/video uchun)
        TimeProvider clock = Arg(args, "--now") is { } now
            ? new ShiftedClock(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture))
            : TimeProvider.System;
        await using var factory = new DemoFactory(Path.Combine(work, "server.db"), registrationKey, clock);
        factory.UseKestrel(o => o.Listen(System.Net.IPAddress.Loopback, port));
        factory.StartServer();
        var url = $"http://127.0.0.1:{port}";
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(url) };
            var installationId = Guid.NewGuid();
            var reg = await http.PostAsJsonAsync(Api.Routes.Installations, new RegisterInstallationRequest("Demo korxona", registrationKey, installationId), Api.Json);
            reg.EnsureSuccessStatusCode();
            var body = (await reg.Content.ReadFromJsonAsync<RegisterInstallationResponse>(Api.Json))!;
            var health = (await http.GetFromJsonAsync<HealthResponse>(Api.Routes.Health, Api.Json))!;
            home.EnsureCreated();
            ServerSettings.Create(null, url, body.ApiKey, body.InstallationId, health.ServerId, "Demo-PC").Write(home);
            var token = await CreateDemoUsersAsync(http, body.ApiKey, body.AdminPassword!);
            if (Arg(args, "--seed") is { } xlsx)
                await new DemoSeed(http, body.ApiKey, token).RunAsync(Path.GetFullPath(xlsx));

            // --setup: yangi o'rnatish ekrani (bo'sh OYLIK_HOME — server.json ham, baza ham yo'q)
            if (Arg(args, "--snapshot") is { } setupDir && args.Contains("--setup"))
                return await SnapshotAsync(args, new ClientHome(Path.Combine(work, "fresh")), Path.GetFullPath(setupDir), null, url, registrationKey);
            if (Arg(args, "--snapshot") is { } outDir)
                return await SnapshotAsync(args, home, Path.GetFullPath(outDir), body.AdminPassword!);

            Console.WriteLine($"Server: {url}");
            Console.WriteLine($"OYLIK_HOME={home.Root}");
            Console.WriteLine($"Login: admin  Parol: {body.AdminPassword}");
            Console.WriteLine($"Boshqa hisoblar (parol {DemoPassword}): buxgalter, rahbar, qorovul. Enter — to'xtatish.");
            Console.ReadLine();
            return 0;
        }
        finally
        {
            await factory.DisposeAsync();
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Demo foydalanuvchilar (buxgalter, rahbar, qorovul) paroli — sintetik; server parolni ≥ 8 belgi talab qiladi (1i).</summary>
    private const string DemoPassword = "demo1234";

    private static async Task<string> CreateDemoUsersAsync(HttpClient http, string apiKey, string adminPassword)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, ApiV2.Routes.Login) { Content = JsonContent.Create(new LoginRequest("admin", adminPassword, "demo"), options: Api.Json) };
        req.Headers.Add(Api.ApiKeyHeader, apiKey);
        using var res = await http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<LoginResponse>(Api.Json))!.Token;
        foreach (var (login, name, role) in new[] { ("buxgalter", "Санжар", UserRole.Buxgalter), ("rahbar", "Олим ака", UserRole.Rahbar), ("qorovul", "Нодир", UserRole.Qorovul) })
        {
            using var create = new HttpRequestMessage(HttpMethod.Post, ApiV2.Routes.Users) { Content = JsonContent.Create(new CreateUserRequest(login, name, role, DemoPassword), options: Api.Json) };
            create.Headers.Add(Api.ApiKeyHeader, apiKey);
            create.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            (await http.SendAsync(create)).EnsureSuccessStatusCode();
        }
        return token;
    }

    private static async Task<int> SnapshotAsync(string[] args, ClientHome home, string outDir, string? password,
        string? setupServer = null, string? setupKey = null)
    {
        var exe = Arg(args, "--exe") ?? Path.Combine(Repo(), "src", "Oylik.Desktop", "bin", "Debug", "net10.0", "Oylik.exe");
        if (!File.Exists(exe))
        {
            Console.Error.WriteLine($"Oylik.exe topilmadi: {exe} (avval dotnet build src/Oylik.Desktop)");
            return 2;
        }
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in setupServer is null ? new[] { "--snapshot", outDir, "--login", Arg(args, "--login") ?? "admin" } : ["--snapshot", outDir, "--server", setupServer])
            start.ArgumentList.Add(a);
        foreach (var name in new[] { "--lang", "--theme" })
            if (Arg(args, name) is { } value)
            {
                start.ArgumentList.Add(name);
                start.ArgumentList.Add(value);
            }
        start.Environment["OYLIK_HOME"] = home.Root;
        if (setupKey is not null)
            start.Environment["OYLIK_SNAPSHOT_REGKEY"] = setupKey; // demo serverning tasodifiy kaliti (haqiqiy emas)
        else
            start.Environment["OYLIK_SNAPSHOT_PASSWORD"] = Arg(args, "--login") is null or "admin" ? password : DemoPassword;
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        Console.WriteLine($"Snapshot: {outDir} (chiqish kodi {process.ExitCode})");
        return process.ExitCode;
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    /// <summary>Berilgan paytdan boshlab haqiqiy tezlikda yuradigan soat.</summary>
    private sealed class ShiftedClock(DateTimeOffset start) : TimeProvider
    {
        private readonly TimeSpan _shift = start - DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _shift;
    }

    private sealed class DemoFactory(string database, string registrationKey, TimeProvider clock) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(clock);
            });
            builder.UseSetting("Oylik:Database", "sqlite");
            builder.UseSetting("ConnectionStrings:Oylik", $"Data Source={database};Pooling=False");
            builder.UseSetting("Oylik:RegistrationKey", registrationKey);
            builder.UseSetting("Oylik:LegacyDesktopSync", "false");
        }
    }
}
