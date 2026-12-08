using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;

namespace Oylik.Server.Tests;

public sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    public void Advance(TimeSpan by) => Now += by;
    public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("UZ", TimeSpan.FromHours(5), "UZ", "UZ");
}

/// <summary>
/// Har test uchun alohida server va SQLite fayli (Oylik:Database=sqlite — EnsureCreated, migratsiyasiz).
/// <paramref name="postgres"/> berilsa — o'sha PostgreSQL'da migratsiyalar bilan (opt-in, <see cref="PostgresTests"/>).
/// <paramref name="legacyDesktopSync"/>: eski v1 testlari uchun sukut true; null — sozlanmaydi (serverning o'z sukuti, B4: false).
/// </summary>
public sealed class TestServer(string? postgres = null, bool? legacyDesktopSync = true) : WebApplicationFactory<Program>
{
    public const string RegistrationKey = "test-registration-key-0123456789abcdef"; // ≥ 32 belgi (B4 1d)
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oylik-server-tests-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// 0.3.4: testlar bitta jarayonda bir nechta «kompyuter»ni (2-zavod, 3-zavod, agentlar) taqlid qiladi — haqiqiy MachineGuid hammasiga
    /// bir xil bo'lib, qayta ulanish qoidasi ularni bir-birining o'rniga bekor qilardi. Klientlar identifikatorsiz yuboradi (eski kalit
    /// nom bo'yicha moslanadi); identifikator qoidasi JoinTests'da so'rovda aniq beriladi, klient yuborishi — Core.Tests'da.
    /// </summary>
    static TestServer() => Oylik.Core.MachineIdentity.Source = _ => null;

    public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.FromHours(5)));

    /// <summary>
    /// B4 (1d): ro'yxat/bootstrap limitlari serverning o'z sukutida (5/daq/IP, jami 30/daq). Aks holda testlar ko'p o'rnatma
    /// ochadi — limit baland qo'yiladi.
    /// </summary>
    public bool DefaultRegistrationLimits { get; init; }

    /// <summary>Qo'shimcha server sozlamalari (masalan <c>Oylik:TrustedProxies</c>).</summary>
    public IReadOnlyDictionary<string, string>? Settings { get; init; }

    /// <summary>Ro'yxat kaliti sozlamasi (null — <see cref="RegistrationKey"/>).</summary>
    public string? RegistrationKeySetting { get; init; }

    /// <summary>Qo'shimcha test xizmatlari (masalan, xato kiritish probasi) — server yaratilishidan oldin beriladi.</summary>
    public Action<IServiceCollection>? ExtraServices { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (postgres is null)
        {
            Directory.CreateDirectory(_dir);
            builder.UseSetting("Oylik:Database", "sqlite");
            // Pooling=False: boshqa test klasslari (parallel) SqliteConnection.ClearAllPools() chaqiradi — u hovuzdagi ulanishni
            // shu server so'rovi ishlatayotgan paytda yopib qo'yardi (ObjectDisposedException: SQLitePCL.sqlite3 → 500, flaky).
            builder.UseSetting("ConnectionStrings:Oylik", $"Data Source={Path.Combine(_dir, "server.db")};Pooling=False");
        }
        else
        {
            builder.UseSetting("Oylik:Database", "postgres");
            builder.UseSetting("ConnectionStrings:Oylik", postgres);
        }
        builder.UseSetting("Oylik:RegistrationKey", RegistrationKeySetting ?? RegistrationKey);
        // 0.3.4: hub-presence fon taymeri haqiqiy vaqtda (30 s) — testda kutilmagan Devices turtkisi (birinchi aloqa) bermasin;
        // testlar HubPresenceWatcher.TouchAsync'ni o'zi chaqiradi (Settings bilan qayta berilishi mumkin)
        builder.UseSetting(HubPresenceWatcher.IntervalSecondsSetting, "3600");
        foreach (var (key, value) in Settings ?? new Dictionary<string, string>())
            builder.UseSetting(key, value);
        if (!DefaultRegistrationLimits)
        {
            builder.UseSetting("Oylik:RegistrationPermitsPerMinute", "10000");
            builder.UseSetting("Oylik:RegistrationGlobalPermitsPerMinute", "10000");
        }
        if (legacyDesktopSync is { } legacy)
            builder.UseSetting("Oylik:LegacyDesktopSync", legacy ? "true" : "false");
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Clock);
            ExtraServices?.Invoke(s);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing); // hovuzsiz — fayl ulanish yopilganda bo'shaydi (global ClearAllPools kerak emas)
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ---------- yordamchilar ----------

    public async Task<(HttpClient Desktop, Guid InstallationId)> RegisterAsync(string name = "Korxona")
    {
        var id = Guid.NewGuid();
        var res = await CreateClient().PostAsJsonAsync(Api.Routes.Installations, new RegisterInstallationRequest(name, RegistrationKey, id), Api.Json);
        res.EnsureSuccessStatusCode();
        var body = (await res.Content.ReadFromJsonAsync<RegisterInstallationResponse>(Api.Json))!;
        Remember(body);
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, body.ApiKey);
        return (client, body.InstallationId);
    }

    // B4 (1b): desktop kaliti boshqaruv yo'llarida (juftlash, join, qurilmalar, yuz, buyruqlar) v2 admin sessiyasi bilan yuradi
    private readonly Dictionary<Guid, string> _adminPasswords = [];
    private readonly Dictionary<string, Guid> _keyInstallations = [];
    private readonly Dictionary<string, string> _adminTokens = [];

    /// <summary>To'g'ridan ro'yxatdan o'tgan (eski klient orqali) o'rnatma — keyin <see cref="AdminAsync"/> ishlashi uchun.</summary>
    public void Remember(RegisterInstallationResponse body)
    {
        _keyInstallations[body.ApiKey] = body.InstallationId;
        if (body.AdminPassword is { } password)
            _adminPasswords[body.InstallationId] = password;
    }

    /// <summary>
    /// Kalitli (sessiyasiz) desktop klienti → o'sha kalit + o'rnatma admin sessiyasi (bir marta kiriladi, keshlanadi). Klientda sessiya
    /// bo'lsa — o'zi. JOIN qilingan kalit uchun <paramref name="installationId"/> beriladi (admin paroli ro'yxatdan o'tishdan).
    /// </summary>
    public async Task<HttpClient> AdminAsync(HttpClient desktop, Guid? installationId = null)
    {
        if (desktop.DefaultRequestHeaders.Authorization is not null)
            return desktop;
        var key = desktop.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).Single();
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, key);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AdminTokenAsync(key, installationId));
        return client;
    }

    /// <summary>
    /// Eski klient (<c>Oylik.Data.Sync.ServerClient</c> — kalitni o'zi qo'shadi) uchun HttpClient: faqat admin sessiyasi (Bearer).
    /// </summary>
    public async Task<HttpClient> AdminHttpAsync(string apiKey, Guid? installationId = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AdminTokenAsync(apiKey, installationId));
        return client;
    }

    /// <summary>O'rnatma admin sessiya tokeni — kalit bo'yicha bir marta kiriladi (kirish chegarasi: daqiqasiga 10).</summary>
    public async Task<string> AdminTokenAsync(string apiKey, Guid? installationId = null)
    {
        if (_adminTokens.TryGetValue(apiKey, out var cached))
            return cached;
        var installation = installationId ?? (_keyInstallations.TryGetValue(apiKey, out var id) ? id
            : throw new InvalidOperationException("Kalit o'rnatmasi noma'lum — installationId bering."));
        var password = _adminPasswords.TryGetValue(installation, out var p) ? p
            : throw new InvalidOperationException("Admin paroli noma'lum (RegisterAsync/RegisterV2Async orqali yarating).");
        var (_, login) = await LoginV2Async(apiKey, "admin", password);
        return _adminTokens[apiKey] = login.Token;
    }

    /// <summary>Bosqich 7: ro'yxatdan o'tish + admin bir martalik paroli; kalitli klient (sessiyasiz).</summary>
    public async Task<(HttpClient Desktop, Guid InstallationId, string ApiKey, string AdminPassword)> RegisterV2Async(string name = "Korxona")
    {
        var id = Guid.NewGuid();
        var res = await CreateClient().PostAsJsonAsync(Api.Routes.Installations, new RegisterInstallationRequest(name, RegistrationKey, id), Api.Json);
        res.EnsureSuccessStatusCode();
        var body = (await res.Content.ReadFromJsonAsync<RegisterInstallationResponse>(Api.Json))!;
        Remember(body);
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, body.ApiKey);
        return (client, body.InstallationId, body.ApiKey, body.AdminPassword!);
    }

    /// <summary>Bosqich 7: v2 kirish → kalit + sessiya (Bearer) bilan klient.</summary>
    public async Task<(HttpClient Client, Contracts.V2.LoginResponse Login)> LoginV2Async(string apiKey, string login, string password)
    {
        var anonymous = CreateClient();
        anonymous.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        var res = await anonymous.PostAsJsonAsync(Contracts.V2.ApiV2.Routes.Login, new Contracts.V2.LoginRequest(login, password, "Test-PC"), Api.Json);
        res.EnsureSuccessStatusCode();
        var body = (await res.Content.ReadFromJsonAsync<Contracts.V2.LoginResponse>(Api.Json))!;
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.Token);
        return (client, body);
    }

    public async Task<string> PairingCodeAsync(HttpClient desktop, Guid installationId)
    {
        var res = await (await AdminAsync(desktop, installationId)).PostAsync(Api.Routes.PairingCodes(installationId), null);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<PairingCodeResponse>(Api.Json))!.Code;
    }

    public async Task<(HttpClient Phone, Guid DeviceId)> PairAsync(HttpClient desktop, Guid installationId, string name = "Qorovul-1")
    {
        var code = await PairingCodeAsync(desktop, installationId);
        var res = await CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, code, name), Api.Json);
        res.EnsureSuccessStatusCode();
        var body = (await res.Content.ReadFromJsonAsync<PairDeviceResponse>(Api.Json))!;
        return (Bearer(body.DeviceToken), body.DeviceId);
    }

    public HttpClient Bearer(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static async Task PutEmployeesAsync(HttpClient desktop, params EmployeeDto[] employees) =>
        (await desktop.PutAsJsonAsync(Api.Routes.Employees, employees, Api.Json)).EnsureSuccessStatusCode();

    public static EmployeeDto Employee(string name, Guid? id = null, bool active = true) =>
        new(id ?? Guid.NewGuid(), name, null, active, DateTimeOffset.UtcNow);
}

/// <summary>
/// SyncHub sinovi: guruhga qo'shilishdan (OnConnectedAsync) oldin kechikish — sekin server/baza. Ulanish va guruh orasidagi
/// turtki <see cref="SyncHubMethods.Ready"/>siz yo'qolishini aniq qayta hosil qiladi. <c>withoutReady</c> — eski server (metod yo'q).
/// </summary>
public sealed class SlowHubJoin(TimeSpan delay, bool withoutReady = false) : Microsoft.AspNetCore.SignalR.IHubFilter
{
    public static Action<IServiceCollection> Services(TimeSpan delay, bool withoutReady = false) => s =>
        s.Configure<Microsoft.AspNetCore.SignalR.HubOptions>(o => // global (yagona hub — SyncHub); HubOptions<T> globaldan ustiga yoziladi
            Microsoft.AspNetCore.SignalR.HubOptionsExtensions.AddFilter(o, new SlowHubJoin(delay, withoutReady)));

    public async Task OnConnectedAsync(Microsoft.AspNetCore.SignalR.HubLifetimeContext context,
        Func<Microsoft.AspNetCore.SignalR.HubLifetimeContext, Task> next)
    {
        await Task.Delay(delay);
        await next(context);
    }

    public ValueTask<object?> InvokeMethodAsync(Microsoft.AspNetCore.SignalR.HubInvocationContext context,
        Func<Microsoft.AspNetCore.SignalR.HubInvocationContext, ValueTask<object?>> next) =>
        withoutReady && context.HubMethodName == SyncHubMethods.Ready
            ? throw new Microsoft.AspNetCore.SignalR.HubException($"Method does not exist ({SyncHubMethods.Ready}).")
            : next(context);
}
