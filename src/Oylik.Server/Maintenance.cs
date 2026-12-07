using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server;

/// <summary>
/// B4 (4b-B): texnik xizmat rejimi (o'tkazish kuni, docs/otkazish-b.md §1.3–§1.11). Yoqiq bo'lsa <c>/api</c> ostidagi har YOZUV so'rovi
/// (GET/HEAD/OPTIONS dan boshqasi) — <see cref="Allowed"/> ro'yxatidan tashqari — 503 + <c>Retry-After</c>, tana <see cref="ProblemDto"/>
/// (<see cref="ProblemCodes.Maintenance"/>). Tekshiruv autentifikatsiyadan OLDIN (<see cref="MaintenanceGate"/>): telefon 401/4xx olmaydi —
/// APK 4xx ni doimiy xato deb hisoblaydi (voqea Failed, 401 da token o'chadi), 503 da esa navbatda saqlab qayta urinadi.
/// Bayroq bazada (<see cref="ServerIdentity.MaintenanceSince"/>), keshlanadi (<see cref="CacheSecondsSetting"/>, sukut 5 s).
/// </summary>
public sealed class MaintenanceMode(IServiceScopeFactory scopes, IConfiguration config, HubConnections hub, ILogger<MaintenanceMode> log)
{
    public const string CacheSecondsSetting = "Oylik:MaintenanceCacheSeconds";
    public const string PollSecondsSetting = "Oylik:MaintenancePollSeconds";
    public const int RetryAfterSeconds = 60;
    public const string Title = "Server texnik xizmatda — yozuv keyinroq qabul qilinadi (o'qish ishlaydi).";

    /// <summary>
    /// Rejim yoqiq bo'lsa ham o'tadigan yozuv yo'llari — runbook §6–§10 va o'tkazish yo'riqnomasi §1.7 (4) shu rejimda bajariladi.
    /// Nomi — test va hujjat uchun. Faqat 503 ni o'tkazib yuboradi: autentifikatsiya va rol tekshiruvi endpoint'da o'zgarmaydi.
    /// </summary>
    public sealed record AllowedWrite(string Name, string Description, Func<string, PathString, bool> Matches);

    public static readonly IReadOnlyList<AllowedWrite> Allowed =
    [
        new("login", "POST " + ApiV2.Routes.Login, (m, p) => m == "POST" && Is(p, ApiV2.Routes.Login)),
        new("logout", "POST " + ApiV2.Routes.Logout, (m, p) => m == "POST" && Is(p, ApiV2.Routes.Logout)),
        new("join", "POST " + Api.Routes.JoinInstallation + " (kompyuter/agent ulanishi, §6, §9, §10)",
            (m, p) => m == "POST" && Is(p, Api.Routes.JoinInstallation)),
        new("join-codes", "POST /api/installations/{id}/join-codes (§9, §10)", (m, p) => m == "POST" && IsIdAction(p, Api.Routes.Installations, "join-codes")),
        new("import-legacy", "POST " + ApiV2.Routes.ImportLegacy + " (§7)", (m, p) => m == "POST" && Is(p, ApiV2.Routes.ImportLegacy)),
        new("admin-keys", ApiV2.Routes.AdminKeys + "/** (kalitlarni bekor qilish, §9)", (_, p) => p.StartsWithSegments(ApiV2.Routes.AdminKeys)),
        new("users", ApiV2.Routes.Users + "/** (hisoblar, parol, §8)", (_, p) => p.StartsWithSegments(ApiV2.Routes.Users)),
        new("sessions", ApiV2.Routes.Sessions + "/** (§8)", (_, p) => p.StartsWithSegments(ApiV2.Routes.Sessions)),
        // §1.7 (4) yaqin takrorni bekor qilish — faqat v2 bekor qilish (Admin/Buxgalter). Qo'lda qo'shish (POST .../events),
        // v1 telefon voqeasi va v1 bekor qilish (/api/attendance/events/...) 503 da qoladi.
        new("void-event", "POST " + ApiV2.Routes.AttendanceEvents + "/{id}/void (§1.7 (4) yaqin takrorni bekor qilish)",
            (m, p) => m == "POST" && IsIdAction(p, ApiV2.Routes.AttendanceEvents, "void")),
    ];

    private static bool Is(PathString path, string route) =>
        path.StartsWithSegments(route, out var rest) && (!rest.HasValue || rest.Value == "/");

    /// <summary>Aynan <c>{prefix}/{guid}/{action}</c> — ortiqcha segment yoki guid bo'lmagan Id o'tmaydi.</summary>
    private static bool IsIdAction(PathString path, string prefix, string action)
    {
        if (!path.StartsWithSegments(prefix, out var rest) || rest.Value is not { } tail)
            return false;
        var parts = tail.Trim('/').Split('/');
        return parts.Length == 2 && Guid.TryParse(parts[0], out _) && string.Equals(parts[1], action, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Bu so'rov rejimga bo'ysunadimi: <c>/api</c> ostida, yozuv metodi, istisno emas.</summary>
    public static bool Guards(HttpRequest request)
    {
        if (!request.Path.StartsWithSegments("/api"))
            return false; // SignalR hub (/hubs/sync) va boshqalar — tegilmaydi
        var method = request.Method.ToUpperInvariant();
        if (method is "GET" or "HEAD" or "OPTIONS")
            return false;
        return !Allowed.Any(a => a.Matches(method, request.Path));
    }

    private readonly long _cacheMs = Math.Max(0, config.GetValue(CacheSecondsSetting, 5)) * 1000L;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private (DateTimeOffset? Since, long ReadAt)? _state;

    /// <summary>A (4b): shu paytgacha bekor qilingan kalitlar hisobga olingan (ochiq hub ulanishlari uzilgan).</summary>
    private DateTimeOffset? _revokedCursor;

    public TimeSpan PollInterval { get; } = TimeSpan.FromSeconds(Math.Max(1, config.GetValue(PollSecondsSetting, 5)));

    /// <summary>Rejim yoqilgan payt (null — o'chiq); kesh eskirgan bo'lsa bazadan o'qiydi.</summary>
    public async ValueTask<DateTimeOffset?> SinceAsync(CancellationToken ct)
    {
        if (_state is { } s && Environment.TickCount64 - s.ReadAt < _cacheMs)
            return s.Since;
        await RefreshAsync(ct);
        return _state?.Since;
    }

    /// <summary>
    /// Bayroqni qayta o'qiydi va oxirgi tekshiruvdan keyin bekor qilingan kalitlarning ochiq hub ulanishlarini uzadi — CLI (alohida
    /// jarayon, masalan <c>merge-installation</c>) bekor qilgan kalit ham bir necha soniyada uziladi (<see cref="MaintenanceWatcher"/>).
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var since = await db.ServerIdentities.AsNoTracking().Where(x => x.Id == ServerIdentity.SingletonId)
                .Select(x => x.MaintenanceSince).FirstOrDefaultAsync(ct);
            if (_state?.Since != since)
                log.LogWarning("Texnik xizmat rejimi: {State}", since is null ? "o'chiq" : $"yoqiq ({since:u} dan)");
            _state = (since, Environment.TickCount64);

            if (_revokedCursor is not { } cursor)
            {
                _revokedCursor = await db.ApiKeys.MaxAsync(k => k.RevokedAt, ct) ?? DateTimeOffset.MinValue;
                return;
            }
            var revoked = await db.ApiKeys.AsNoTracking().Where(k => k.RevokedAt > cursor)
                .Select(k => new { k.Id, k.RevokedAt }).ToListAsync(ct);
            if (revoked.Count == 0)
                return;
            hub.AbortKeys(revoked.Select(k => k.Id));
            _revokedCursor = revoked.Max(k => k.RevokedAt);
        }
        finally
        {
            _refresh.Release();
        }
    }

    // ---------- Operator (CLI) ----------

    /// <summary>Yoqadi/o'chiradi; holat o'zgarsa har o'rnatma auditiga yoziladi. Qaytaradi: o'zgardimi.</summary>
    public static async Task<bool> SetAsync(ServerDb db, bool on, DateTimeOffset now, string machine)
    {
        await new ServerInfo().LoadAsync(db); // qator bo'lmasa yaratiladi (server bir marta ham ishga tushmagan baza)
        var row = await db.ServerIdentities.FirstAsync(x => x.Id == ServerIdentity.SingletonId);
        if ((row.MaintenanceSince is not null) == on)
            return false;
        var old = row.MaintenanceSince;
        row.MaintenanceSince = on ? now : null;
        foreach (var installation in await db.Installations.AsNoTracking().Select(i => i.Id).ToListAsync())
            db.AuditLog.Add(new AuditRecord
            {
                InstallationId = installation,
                At = now,
                Machine = machine,
                Entity = "Server",
                EntityId = row.ServerId,
                Field = "Maintenance",
                OldValue = old is null ? "off" : "on",
                NewValue = on ? "on" : "off",
                Comment = "texnik xizmat rejimi (server operatori)",
            });
        await db.SaveChangesAsync();
        return true;
    }

    public static async Task<DateTimeOffset?> ReadAsync(ServerDb db) =>
        await db.ServerIdentities.AsNoTracking().Where(x => x.Id == ServerIdentity.SingletonId).Select(x => x.MaintenanceSince).FirstOrDefaultAsync();
}

/// <summary>Autentifikatsiya va tana o'qilishidan OLDIN: rejim yoqiq bo'lsa yozuv so'roviga 503 + Retry-After.</summary>
public sealed class MaintenanceGate(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, MaintenanceMode mode)
    {
        if (!MaintenanceMode.Guards(http.Request) || await mode.SinceAsync(http.RequestAborted) is null)
        {
            await next(http);
            return;
        }
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        http.Response.Headers.RetryAfter = MaintenanceMode.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await http.Response.WriteAsJsonAsync(new ProblemDto(StatusCodes.Status503ServiceUnavailable, MaintenanceMode.Title, ProblemCodes.Maintenance),
            Api.Json, "application/problem+json");
    }
}

/// <summary>
/// Fon: bayroq va bekor qilingan kalitlarni <see cref="MaintenanceMode.PollInterval"/> da qayta o'qiydi (so'rov bo'lmasa ham — CLI
/// o'zgarishi bir necha soniyada amalga oshadi).
/// </summary>
public sealed class MaintenanceWatcher(MaintenanceMode mode, ILogger<MaintenanceWatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(mode.PollInterval);
        do
        {
            try
            {
                await mode.RefreshAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Texnik xizmat bayrog'ini o'qib bo'lmadi");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
