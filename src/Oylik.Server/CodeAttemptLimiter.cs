using System.Globalization;
using System.Threading.RateLimiting;

namespace Oylik.Server;

/// <summary>
/// B4 (N1): juftlash (telefon) va JOIN kodlarini taxmin qilishdan himoya — IP bo'yicha emas, so'rov TANASIDAGI InstallationId bo'yicha
/// (Docker Desktop'da LAN va tunnel so'rovlari bitta shlyuz IP'sidan ko'rinadi: IP limiti hammani bloklardi). Sanaladi faqat
/// muvaffaqiyatsiz urinish (noto'g'ri, ishlatilgan, muddati o'tgan kod): o'rnatmaga daqiqasiga <see cref="PermitsSetting"/> xato, so'ng 429.
/// Kod 10 daqiqa yashaydi — ≤ 50 taxmin, 6 xonali kodda ehtimol juda kichik. O'rnatma GUID'ini bilmagan hujumchi haqiqiy o'rnatmaga ta'sir
/// qila olmaydi. Noma'lum InstallationId — bitta qo'pol umumiy chegara (<see cref="UnknownPermitsSetting"/>; kod jadvali so'ralmaydi, faqat
/// o'rnatma bor-yo'qligi). InstallationId'siz juftlash (eski APK, qo'lda kiritish) — avvalgidek IP bo'yicha, har urinish sanaladi.
/// Limit oynasi va hisoblagichlar xotirada (server qayta ishga tushsa — nol), bo'sh bo'limlar o'zi tozalanadi.
/// </summary>
public sealed class CodeAttemptLimiter(IConfiguration config) : IDisposable
{
    public const string PermitsSetting = "Oylik:PairPermitsPerMinute";
    public const string UnknownPermitsSetting = "Oylik:UnknownInstallationPermitsPerMinute";
    public const int DefaultPermits = 5;
    public const int DefaultUnknownPermits = 60;

    public const string PairScope = "pair";
    public const string JoinScope = "join";

    private readonly PartitionedRateLimiter<string> _failures = Create(config.GetValue(PermitsSetting, DefaultPermits));
    private readonly PartitionedRateLimiter<string> _ip = Create(config.GetValue(PermitsSetting, DefaultPermits));
    private readonly PartitionedRateLimiter<string> _unknown = Create(config.GetValue(UnknownPermitsSetting, DefaultUnknownPermits));

    private static PartitionedRateLimiter<string> Create(int permits) => PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, permits), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    /// <summary>Shu o'rnatmaga (shu yo'lda) urinish mumkinmi — xatolar limiti to'lmagan. Sanamaydi.</summary>
    public bool CanTry(string scope, Guid installationId, out TimeSpan retryAfter) => Check(_failures, $"{scope}:{installationId}", 0, out retryAfter);

    /// <summary>Muvaffaqiyatsiz urinish (kod topilmadi, ishlatilgan, muddati o'tgan) — o'rnatma hisobiga.</summary>
    public void Failed(string scope, Guid installationId) => Check(_failures, $"{scope}:{installationId}", 1, out _);

    /// <summary>Noma'lum InstallationId bilan urinish — umumiy hisobga (juftlash va JOIN birga).</summary>
    public bool TryUnknown(out TimeSpan retryAfter) => Check(_unknown, "unknown", 1, out retryAfter);

    /// <summary>InstallationId'siz juftlash — IP bo'yicha, har urinish.</summary>
    public bool TryIp(string scope, string? ip, out TimeSpan retryAfter) => Check(_ip, $"{scope}:{ip ?? "unknown"}", 1, out retryAfter);

    private static bool Check(PartitionedRateLimiter<string> limiter, string key, int permits, out TimeSpan retryAfter)
    {
        using var lease = limiter.AttemptAcquire(key, permits);
        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : TimeSpan.FromMinutes(1);
        return lease.IsAcquired;
    }

    /// <summary>Rad javobi — limiter middleware'i kabi kodsiz 429 + Retry-After.</summary>
    public static IResult Rejected(HttpContext http, TimeSpan retryAfter)
    {
        http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    public void Dispose()
    {
        _failures.Dispose();
        _ip.Dispose();
        _unknown.Dispose();
    }
}
