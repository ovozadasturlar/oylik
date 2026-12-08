using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.V2;

// ---------- API v2: kirish (docs/api-v2.md §1–2) ----------
// Har so'rov: X-Api-Key (o'rnatma kaliti — kompyuter, Desktop turi) + Authorization: Bearer <sessiya> (foydalanuvchi).
// Rol har so'rovda serverda tekshiriladi. Telefon tokeni va agent kaliti v2 foydalanuvchi yo'llariga kirolmaydi (403).

/// <summary>
/// Parol xeshi: PBKDF2-HMAC-SHA256, tasodifiy tuz. Format: <c>pbkdf2-sha256$iter$salt$hash</c> (base64). B4 (1i): 600 000 iteratsiya
/// (OWASP 2023); eskisi (100 000) muvaffaqiyatli kirishda qayta xeshlanadi (<see cref="NeedsRehash"/>).
/// </summary>
public static class PasswordHasher
{
    public const int DefaultIterations = 600_000;
    private const string Scheme = "pbkdf2-sha256";
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public static string Hash(string password, int iterations = DefaultIterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return $"{Scheme}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(Derive(password, salt, iterations))}";
    }

    public static bool Verify(string? password, string stored)
    {
        if (password is null)
            return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations) || iterations <= 0)
            return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            return CryptographicOperations.FixedTimeEquals(Derive(password, salt, iterations), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Saqlangan xesh joriy sozlamadan kuchsizroq (kam iteratsiya) — to'g'ri parol bilan kirilganda qayta xeshlanadi.</summary>
    public static bool NeedsRehash(string stored)
    {
        var parts = stored.Split('$');
        return parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations) || iterations < DefaultIterations;
    }

    /// <summary>Bir martalik parol (birinchi admin): 12 belgi, chalkash harflarsiz (0/O, 1/l/I yo'q).</summary>
    public static string NewPassword()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return string.Create(12, alphabet, (span, a) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = a[RandomNumberGenerator.GetInt32(a.Length)];
        });
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
}

/// <summary>v2 chaqiruvchisi: o'rnatma + kompyuter (kalit) + foydalanuvchi (sessiya).</summary>
public sealed record V2Caller(
    Guid InstallationId,
    Guid ApiKeyId,
    string Machine,
    Guid UserId,
    string Login,
    UserRole Role,
    Guid SessionId,
    string? IpAddress)
{
    public static V2Caller Get(HttpContext ctx) => (V2Caller)ctx.Items[typeof(V2Caller)]!;
}

/// <summary>Xato javobi — <see cref="ProblemDto"/> (application/problem+json).</summary>
public static class V2Results
{
    public static IResult Problem(int status, string code, string title, string? detail = null, object? current = null) =>
        Results.Json(
            new ProblemDto(status, title, code, detail,
                current is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(current, Api.Json)),
            Api.Json, "application/problem+json", status);

    public static IResult Forbidden(string title = "Bu amal uchun ruxsat yo'q.") =>
        Problem(StatusCodes.Status403Forbidden, ProblemCodes.NoPermission, title);

    public static IResult Validation(string title) => Problem(StatusCodes.Status400BadRequest, ProblemCodes.Validation, title);

    public static IResult NotFound(string title = "Topilmadi.") => Problem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, title);

    public static IResult Conflict(object current, string title = "Yozuv boshqa joyda o'zgargan.") =>
        Problem(StatusCodes.Status409Conflict, ProblemCodes.RowConflict, title, current: current);

    /// <summary>B4 (3a): klient Id'si bilan yozuv bor, lekin boshqa ma'lumot bilan — takror emas, yangi yozilmaydi.</summary>
    public static IResult IdConflict(string title = "Bu Id bilan boshqa ma'lumot allaqachon saqlangan.") =>
        Problem(StatusCodes.Status409Conflict, ProblemCodes.IdConflict, title);
}

/// <summary>Kalit (Desktop) + sessiya + rol. <paramref name="roles"/> bo'sh — har qanday faol foydalanuvchi.</summary>
public sealed class V2AuthFilter(UserRole[] roles) : IEndpointFilter
{
    /// <summary>LastSeenAt/uzaytirish har so'rovda emas — bir daqiqada bir marta yoziladi.</summary>
    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(1);

    /// <summary>B4 (1i): sessiyaning mutlaq chegarasi — ishlatilib tursa ham kirishdan 7 kun o'tgach qayta kirish kerak.</summary>
    public static readonly TimeSpan MaxSessionAge = TimeSpan.FromDays(7);

    /// <summary>Yangi muddat: <see cref="ApiV2.SessionLifetime"/> (sirpanuvchi), lekin <see cref="MaxSessionAge"/> dan oshmaydi.</summary>
    public static DateTimeOffset ExtendedExpiry(DateTimeOffset createdAt, DateTimeOffset now) =>
        new[] { now + ApiV2.SessionLifetime, createdAt + MaxSessionAge }.Min();

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var db = http.RequestServices.GetRequiredService<ServerDb>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        var key = http.Request.Headers[Api.ApiKeyHeader].ToString();
        var bearer = BearerOf(http);
        if (key.Length == 0)
            return bearer is null
                ? V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Kalit yoki sessiya yo'q.")
                : V2Results.Forbidden("Telefon tokeni bilan bu yo'lga kirib bo'lmaydi."); // qurilma (telefon) tokeni — v2 emas

        var apiKey = await ApiKeyAuth.FindActiveAsync(db, key); // B4 (4b-A): bekor qilingan kalit — noto'g'ri kalit kabi
        if (apiKey is null)
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Kalit noto'g'ri.");
        if (apiKey.Kind != ClientKind.Desktop)
            return V2Results.Forbidden("Bu kalit turiga ruxsat yo'q.");
        if (bearer is null)
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Kirish kerak.");

        var now = clock.GetUtcNow();
        var tokenHash = Secrets.Hash(bearer);
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.TokenHash == tokenHash);
        if (session is null || session.InstallationId != apiKey.InstallationId || session.RevokedAt is not null || session.ExpiresAt <= now
            || now - session.CreatedAt >= MaxSessionAge)
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Sessiya tugagan — qayta kiring.");
        if (session.ApiKeyId != apiKey.Id) // B4 (1i): sessiya qaysi kompyuter kaliti bilan ochilgan bo'lsa, faqat o'sha bilan
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Sessiya boshqa kompyuterda ochilgan — qayta kiring.");
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId && u.InstallationId == session.InstallationId);
        if (user is not { IsActive: true })
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Hisob o'chirilgan.");
        if (roles.Length > 0 && !roles.Contains(user.Role))
            return V2Results.Forbidden();

        if (session.LastSeenAt is null || now - session.LastSeenAt >= TouchEvery)
        {
            session.LastSeenAt = now;
            session.ExpiresAt = ExtendedExpiry(session.CreatedAt, now); // ishlatilganda uzayadi, lekin mutlaq chegaradan oshmaydi
            await db.SaveChangesAsync();
        }
        await ApiKeyAuth.TouchAsync(db, apiKey, now, http.RequestServices.GetRequiredService<SyncNotifier>());

        http.Items[typeof(V2Caller)] = new V2Caller(apiKey.InstallationId, apiKey.Id, apiKey.Name, user.Id, user.Login, user.Role,
            session.Id, http.Connection.RemoteIpAddress?.ToString());
        return await next(context);
    }

    internal static string? BearerOf(HttpContext http) =>
        http.Request.Headers.Authorization.ToString() is { } auth && auth.StartsWith(ApiV2.BearerScheme + " ", StringComparison.OrdinalIgnoreCase)
            ? auth[(ApiV2.BearerScheme.Length + 1)..].Trim() is { Length: > 0 } token ? token : null
            : null;
}

public static class V2AuthExtensions
{
    /// <summary>Kalit + sessiya; rollar berilmasa — har qanday faol foydalanuvchi.</summary>
    public static TBuilder RequireUser<TBuilder>(this TBuilder builder, params UserRole[] roles) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(new V2AuthFilter(roles));
}

/// <summary>Audit yozuvi (TZ 5.9): kim/qayerdan — chaqiruvchidan.</summary>
public static class V2Audit
{
    public static void Add(ServerDb db, V2Caller caller, DateTimeOffset at, string entity, Guid entityId, string field,
        string? oldValue, string? newValue, string? comment = null, Guid? employeeId = null, Guid? periodId = null) =>
        db.AuditLog.Add(new AuditRecord
        {
            InstallationId = caller.InstallationId,
            At = at,
            UserId = caller.UserId == Guid.Empty ? null : caller.UserId, // v1 kalit (agent/eski desktop) — hisobsiz
            UserLogin = caller.Login,
            Machine = caller.Machine,
            IpAddress = caller.IpAddress,
            Entity = entity,
            EntityId = entityId,
            EmployeeId = employeeId,
            PeriodId = periodId,
            Field = field,
            OldValue = Clip(oldValue),
            NewValue = Clip(newValue),
            Comment = Clip(comment),
        });

    public static string? Clip(string? value, int max = AuditRecord.ValueMaxLength) => value is { } v && v.Length > max ? v[..max] : value;
}
