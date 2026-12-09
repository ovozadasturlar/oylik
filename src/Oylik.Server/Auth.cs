using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;

namespace Oylik.Server;

public static class Secrets
{
    /// <summary>32 bayt tasodifiy, base64url — API kalit / qurilma tokeni.</summary>
    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>Kalitlar yuqori entropiyali, shuning uchun SHA-256 yetarli (sekin hash shart emas).</summary>
    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public static string NewPairingCode() =>
        RandomNumberGenerator.GetInt32(0, (int)Math.Pow(10, Api.PairingCodeLength)).ToString(new string('0', Api.PairingCodeLength));

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

[Flags]
public enum CallerKind
{
    Desktop = 1,
    Device = 2,
    /// <summary>Bosqich 5: agent kaliti (X-Api-Key, <see cref="ClientKind.Agent"/>) — faqat aniq ruxsat etilgan endpointlar.</summary>
    Agent = 4,
    /// <summary>Desktop va telefon (agent EMAS — agentga kerak bo'lsa aniq qo'shiladi).</summary>
    Any = Desktop | Device,
}

/// <summary>
/// Autentifikatsiya qilingan chaqiruvchi: desktop/agent (X-Api-Key, <paramref name="Kind"/>) yoki telefon (Bearer deviceToken).
/// </summary>
/// <param name="ApiKeyId">X-Api-Key yozuvining Id'si; agent uchun — uning AgentId'si (ko'p-zavod).</param>
public sealed record Caller(Guid InstallationId, Guid? DeviceId, ClientKind? Kind = null, Guid? ApiKeyId = null)
{
    public bool IsDevice => DeviceId is not null;
    public bool IsAgent => Kind == ClientKind.Agent;

    public static Caller Get(HttpContext ctx) => (Caller)ctx.Items[typeof(Caller)]!;
}

/// <summary>Endpoint filtri: ruxsat etilgan chaqiruvchi turini tekshiradi, aks holda 401.</summary>
public sealed class AuthFilter(CallerKind allowed) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var db = http.RequestServices.GetRequiredService<ServerDb>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        Caller? caller = null;
        if ((allowed & (CallerKind.Desktop | CallerKind.Agent)) != 0
            && http.Request.Headers[Api.ApiKeyHeader].ToString() is { Length: > 0 } key)
        {
            // Bosqich 3: kalitlar alohida jadvalda (o'rnatmaga 1:ko'p — har mashina o'z kaliti). B4 (4b-A): bekor qilingani — 401.
            var apiKey = await ApiKeyAuth.FindActiveAsync(db, key);
            if (apiKey is not null)
            {
                // Bosqich 5: kalit to'g'ri, lekin turi bu endpointga ruxsat etilmagan — 403 (401 emas: kalitni o'zgartirish yordam bermaydi)
                var kind = apiKey.Kind == ClientKind.Agent ? CallerKind.Agent : CallerKind.Desktop;
                if (!allowed.HasFlag(kind))
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Bu kalit turiga ruxsat yo'q.");
                await ApiKeyAuth.TouchAsync(db, apiKey, clock.GetUtcNow(), http.RequestServices.GetRequiredService<SyncNotifier>());
                caller = new Caller(apiKey.InstallationId, null, apiKey.Kind, apiKey.Id);
            }
        }
        else if (allowed.HasFlag(CallerKind.Device)
                 && http.Request.Headers.Authorization.ToString() is { } auth
                 && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var hash = Secrets.Hash(auth["Bearer ".Length..].Trim());
            var device = await db.Devices.FirstOrDefaultAsync(d => d.TokenHash == hash && d.IsActive);
            if (device is not null)
            {
                device.LastSeenAt = clock.GetUtcNow();
                // 0.3.5: eski ilovada (identifikatorsiz) bog'langan telefon yangilangach sarlavhada identifikatorini yuboradi — qatorga yoziladi
                // (bo'sh bo'lsa va o'rnatmada boshqa qatorda yo'q bo'lsa); keyingi qayta bog'lash shu qatorni topadi. Yozilgani almashtirilmaydi.
                if (device.HardwareId is null
                    && Endpoints.ValidMachineId(http.Request.Headers[Api.HardwareIdHeader].ToString()) is { } hardwareId
                    && !await db.Devices.AnyAsync(d => d.InstallationId == device.InstallationId && d.HardwareId == hardwareId))
                    device.HardwareId = hardwareId;
                await db.SaveChangesAsync();
                caller = new Caller(device.InstallationId, device.Id);
            }
        }

        if (caller is null)
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Kalit yoki token noto'g'ri.");

        http.Items[typeof(Caller)] = caller;
        return await next(context);
    }
}

/// <summary>
/// B4 (1b): desktop kaliti yolg'iz (sessiyasiz, rolsiz) boshqaruv amallarini bajarmaydi — chaqiruvchi desktop kaliti bo'lsa v2 sessiya
/// (<c>Authorization: Bearer</c>) va rol talab qilinadi (<see cref="V2.V2AuthFilter"/>). Agent kaliti va telefon tokeni o'zgarmaydi
/// (ular uchun ruxsatni <see cref="AuthFilter"/> belgilaydi). <see cref="AuthFilter"/>dan KEYIN qo'yiladi.
/// </summary>
public sealed class DesktopUserGate(Contracts.V2.UserRole[] roles) : IEndpointFilter
{
    private readonly V2.V2AuthFilter _session = new(roles);

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        Caller.Get(context.HttpContext) is { IsDevice: false, IsAgent: false }
            ? _session.InvokeAsync(context, next)
            : next(context);
}

public static class AuthExtensions
{
    /// <summary>B4 (1f): anonim yo'l — tana <see cref="Endpoints.AnonymousMaxBodyBytes"/> dan katta bo'lsa 413 (o'qilmaydi).</summary>
    public static RouteHandlerBuilder WithAnonymousBodyLimit(this RouteHandlerBuilder builder) =>
        builder.WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(Endpoints.AnonymousMaxBodyBytes));

    /// <summary>B4 (1d): ro'yxat kaliti bilan yo'llar — IP bo'yicha va jami cheklov.</summary>
    public static RouteHandlerBuilder RequireRegistrationLimits(this RouteHandlerBuilder builder) =>
        RegistrationGlobalLimit.RequireRegistrationLimits(builder);

    /// <summary>B4 (1b): telefon juftlash, join kodi, qurilmalar, yuz, terminal buyruqlari — desktop tomonidan faqat shu rollar.</summary>
    public static readonly Contracts.V2.UserRole[] DeviceManagers = [Contracts.V2.UserRole.Admin, Contracts.V2.UserRole.Buxgalter];

    public static TBuilder RequireCaller<TBuilder>(this TBuilder builder, CallerKind kind) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(new AuthFilter(kind));

    /// <summary>
    /// A1 (0.3.5): kompyuter va agent ulanish kodi — faqat Admin (yangi kalit = o'rnatmaga to'liq kirish yoki terminal egasi). Telefon
    /// bog'lash kodi va qurilmalar — <see cref="DeviceManagers"/>.
    /// </summary>
    public static readonly Contracts.V2.UserRole[] JoinCodeIssuers = [Contracts.V2.UserRole.Admin];

    /// <summary><see cref="RequireCaller{TBuilder}"/> + desktop kaliti bo'lsa v2 sessiya va <paramref name="roles"/> (berilmasa <see cref="DeviceManagers"/>) roli.</summary>
    public static TBuilder RequireCallerWithDesktopUser<TBuilder>(this TBuilder builder, CallerKind kind, Contracts.V2.UserRole[]? roles = null)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(new AuthFilter(kind)).AddEndpointFilter(new DesktopUserGate(roles ?? DeviceManagers));
}

/// <summary>
/// B4 (1d): ro'yxat kaliti bilan yo'llarning JAMI cheklovi (barcha IP'lar) — IP bo'yicha cheklovni ko'p manzildan aylanishga qarshi.
/// Daqiqasiga <see cref="ServerOptions.RegistrationGlobalPermitsPerMinute"/>; oshsa 429. DI singleton — barcha yo'llar bitta hisobda
/// (<see cref="RequireRegistrationLimits"/>; <c>AddEndpointFilter&lt;T&gt;</c> har yo'lga alohida nusxa yaratardi).
/// </summary>
public sealed class RegistrationGlobalLimit(Microsoft.Extensions.Options.IOptions<ServerOptions> options) : IEndpointFilter, IDisposable
{
    /// <summary>IP bo'yicha (<see cref="Endpoints.RegistrationRateLimitPolicy"/>) + jami (shu singleton) cheklov.</summary>
    public static RouteHandlerBuilder RequireRegistrationLimits(RouteHandlerBuilder builder) =>
        builder.RequireRateLimiting(Endpoints.RegistrationRateLimitPolicy)
            .AddEndpointFilter((context, next) =>
                context.HttpContext.RequestServices.GetRequiredService<RegistrationGlobalLimit>().InvokeAsync(context, next));

    private readonly System.Threading.RateLimiting.FixedWindowRateLimiter _limiter = new(new()
    {
        PermitLimit = Math.Max(1, options.Value.RegistrationGlobalPermitsPerMinute),
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
    });

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        using var lease = _limiter.AttemptAcquire();
        if (!lease.IsAcquired)
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Juda ko'p urinish — birozdan keyin qayta urining.");
        return await next(context);
    }

    public void Dispose() => _limiter.Dispose();
}
