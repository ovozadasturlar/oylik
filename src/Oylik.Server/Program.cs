using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Oylik.Contracts;
using Oylik.Server;

var builder = WebApplication.CreateBuilder(args);
// B4 (1g): `dotnet Oylik.Server.dll admin …` — operator buyrug'i: konsolga faqat natija (EF/host loglari aralashmaydi)
if (AdminCli.IsAdminCommand(args))
    builder.Logging.ClearProviders();

builder.Services.Configure<ServerOptions>(builder.Configuration.GetSection("Oylik"));
builder.Services.Configure<ServerHostOptions>(builder.Configuration.GetSection("Server"));
builder.Services.AddSingleton<ServerInfo>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<WriteGate>();
builder.Services.AddSingleton<Oylik.Server.V2.PayrollGate>();
builder.Services.AddScoped<Oylik.Server.V2.PayrollWorkspace>();
builder.Services.AddProblemDetails();
// Bosqich 4: real-time "turtki" (nudge-then-sync) — ma'lumot HTTP sinxron orqali, hub faqat "o'zgarish bor" deydi.
builder.Services.AddSignalR().AddJsonProtocol(o =>
{
    var api = Api.Json;
    o.PayloadSerializerOptions.PropertyNamingPolicy = api.PropertyNamingPolicy;
    o.PayloadSerializerOptions.PropertyNameCaseInsensitive = api.PropertyNameCaseInsensitive;
    foreach (var c in api.Converters)
        o.PayloadSerializerOptions.Converters.Add(c);
});
builder.Services.AddSingleton<SyncNotifier>();
builder.Services.AddSingleton<HubConnections>(); // B4 (4b-A): bekor qilingan kalit ulanishlarini uzish
builder.Services.AddSingleton<MaintenanceMode>(); // B4 (4b-B): texnik xizmat rejimi (bayroq keshi) + CLI bekor qilgan kalitlar
builder.Services.AddHostedService<MaintenanceWatcher>();

// Baza: prod — PostgreSQL (default), testlar — SQLite (Oylik:Database=sqlite). Ulanish satri: ConnectionStrings:Oylik.
var provider = ServerDb.ParseProvider(builder.Configuration["Oylik:Database"]);
var connection = builder.Configuration.GetConnectionString("Oylik");
if (provider == DatabaseProvider.Sqlite && string.IsNullOrWhiteSpace(connection))
    connection = "Data Source=data/oylik-server.db";
else if (string.IsNullOrWhiteSpace(connection))
    throw new InvalidOperationException(
        "ConnectionStrings:Oylik berilmagan (env ConnectionStrings__Oylik) — PostgreSQL ulanish satri kerak (docs/server-postgres.md).");
builder.Services.AddDbContext<ServerDb>(o =>
{
    if (provider == DatabaseProvider.Sqlite)
        o.UseSqlite(connection);
    else
        o.UseNpgsql(connection);
});

builder.Services.ConfigureHttpJsonOptions(o =>
{
    var api = Api.Json;
    o.SerializerOptions.PropertyNamingPolicy = api.PropertyNamingPolicy;
    o.SerializerOptions.PropertyNameCaseInsensitive = api.PropertyNameCaseInsensitive;
    foreach (var c in api.Converters)
        o.SerializerOptions.Converters.Add(c);
});

// Bog'lash kodini taxmin qilishdan himoya: IP bo'yicha daqiqasiga N urinish → 429.
var pairPermits = builder.Configuration.GetValue("Oylik:PairPermitsPerMinute", 5);
// B4 (1i): login — IP + login juftligi bo'yicha (LoginThrottle, handler ichida); bu yerda faqat IP bo'yicha qo'pol chegara.
var loginIpPermits = builder.Configuration.GetValue(Oylik.Server.V2.LoginThrottle.IpPermitsSetting, Oylik.Server.V2.LoginThrottle.DefaultIpPermits);
builder.Services.AddSingleton<Oylik.Server.V2.LoginThrottle>();
var registrationPermits = builder.Configuration.GetValue("Oylik:RegistrationPermitsPerMinute", 5);
builder.Services.AddSingleton<RegistrationGlobalLimit>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(Endpoints.PairRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = pairPermits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Bosqich 7: v2 kirish (login/parol). B4 (1i): bu — bitta IP'dan juda ko'p turli login urinishiga qo'pol chegara (xotira);
    // asosiy limit IP + login juftligi bo'yicha (LoginThrottle) — bir hisobga hujum boshqalarni bloklamaydi.
    o.AddPolicy(Oylik.Server.V2.AuthEndpoints.LoginRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = loginIpPermits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Bosqich 3: ulanish kodi ham xuddi shunday cheklanadi (alohida hisob — telefon bog'lash urinishlari bilan aralashmaydi).
    // B4 (1d): ro'yxat kaliti bilan yo'llar — IP bo'yicha (jami cheklov — RegistrationGlobalLimit).
    o.AddPolicy(Endpoints.RegistrationRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = registrationPermits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy(Endpoints.JoinRateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = pairPermits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// B4 (1e): haqiqiy mijoz IP'si — X-Forwarded-For faqat Oylik:TrustedProxies dagi proksidan; sukut — ishonilmaydi.
var trustedProxies = TrustedProxies.Parse(builder.Configuration[TrustedProxies.Setting]);
builder.Services.Configure<ForwardedHeadersOptions>(o => TrustedProxies.Configure(o, trustedProxies));

builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = BodyLimits.Default); // B4 (1f-2): 30 MB sukut o'rniga; katta yo'llar — o'z limiti

var app = builder.Build();

// B4 (1g): operator buyrug'i ishlab turgan server bazasida — migratsiya qo'llanmaydi, veb-server ishga tushmaydi
if (AdminCli.IsAdminCommand(args))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8; // Windows konsoli: «», ·, —
    using var cliScope = app.Services.CreateScope();
    return await AdminCli.RunAsync(args, cliScope.ServiceProvider.GetRequiredService<ServerDb>(),
        app.Services.GetRequiredService<TimeProvider>(), Console.Out,
        Oylik.Server.V2.PayrollWorkspace.ResolveZone(app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value.TimeZone));
}

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
    if (provider == DatabaseProvider.Sqlite)
    {
        // Testlar / lokal sinov: migratsiyalar PostgreSQL uchun — SQLite'da sxema modeldan yaratiladi.
        var dataSource = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connection).DataSource;
        if (Path.GetDirectoryName(Path.GetFullPath(dataSource)) is { } dir)
            Directory.CreateDirectory(dir);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    }
    else
    {
        // Toza bazada EF Migrate tarix jadvalini yaratishdan oldin uni o'qiydi va zararsiz "Failed executing DbCommand"
        // xatosini loglaydi (mijozni chalg'itadi) — jadvalni oldindan yaratamiz (CREATE TABLE IF NOT EXISTS).
        // Baza o'zi yo'q bo'lsa (test) — MigrateAsync uni yaratadi; bu holatda tekshiruv kerak emas.
        if (await db.GetService<IRelationalDatabaseCreator>().ExistsAsync())
            await db.GetService<IHistoryRepository>().CreateIfNotExistsAsync();
        await db.Database.MigrateAsync();
    }
    var info = app.Services.GetRequiredService<ServerInfo>();
    await info.LoadAsync(db);
    app.Logger.LogInformation("Baza: {Provider} · Server ID: {ServerId}", provider, info.ServerId);
    await app.Services.GetRequiredService<MaintenanceMode>().RefreshAsync(CancellationToken.None); // bayroq va bekor qilingan kalitlar kursori
}

app.Logger.LogInformation("Ishonchli proksilar (X-Forwarded-For): {Proxies}",
    trustedProxies.Count == 0 ? "yo'q — sarlavha e'tiborsiz" : string.Join(", ", trustedProxies));
foreach (var warning in TrustedProxies.Warnings(trustedProxies))
    app.Logger.LogWarning("Oylik:TrustedProxies xavfli: {Warning}", warning);
var registrationKey = app.Configuration["Oylik:RegistrationKey"] ?? "";
if (registrationKey.Length == 0)
    app.Logger.LogWarning("Oylik:RegistrationKey berilmagan — yangi o'rnatmalar ro'yxatdan o'ta olmaydi.");
else if (registrationKey.Length < ServerOptions.MinRegistrationKeyLength)
    app.Logger.LogWarning("Oylik:RegistrationKey juda qisqa ({Length} < {Min} belgi) — ro'yxat YOPIQ. Uzun tasodifiy kalit yozing (.env.example).",
        registrationKey.Length, ServerOptions.MinRegistrationKeyLength);

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseMiddleware<MaintenanceGate>(); // B4 (4b-B): autentifikatsiya, limit va tana o'qilishidan OLDIN — yozuvga 503 + Retry-After
app.UseRateLimiter();
app.UseMiddleware<RequestBodyLimit>(); // B4 (1f, 1f-2): tana limiti o'qishdan oldin (anonim 64 KB, sukut 2 MB, katta yo'llar — BodyLimits)
app.UseSyncHubAuth();
Endpoints.Map(app);
app.MapHub<SyncHub>(Api.Routes.SyncHub);

app.Run();
return 0;

public partial class Program;
