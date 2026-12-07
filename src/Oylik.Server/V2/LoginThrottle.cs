using System.Threading.RateLimiting;

namespace Oylik.Server.V2;

/// <summary>
/// B4 (1i): kirish limiti IP + LOGIN juftligi bo'yicha (login trim + kichik harf) — bir hisobga hujum boshqa hisoblarni bloklamaydi
/// (Docker Desktop'da LAN va tunnel so'rovlari bitta shlyuz IP'sidan ko'rinadi). Login so'rov tanasida — handler ichida, parse'dan keyin
/// tekshiriladi (middleware partition tanani o'qimaydi). Bitta IP'dan juda ko'p turli login — <see cref="AuthEndpoints.LoginRateLimitPolicy"/>
/// (IP bo'yicha qo'pol chegara, <see cref="IpPermitsSetting"/>) — juftliklar xotirani to'ldirmaydi.
/// </summary>
public sealed class LoginThrottle(IConfiguration config) : IDisposable
{
    public const string PermitsSetting = "Oylik:LoginPermitsPerMinute";
    public const string IpPermitsSetting = "Oylik:LoginIpPermitsPerMinute";
    public const int DefaultPermits = 10;
    public const int DefaultIpPermits = 60;

    private readonly PartitionedRateLimiter<string> _limiter = Create(Math.Max(1, config.GetValue(PermitsSetting, DefaultPermits)));

    private static PartitionedRateLimiter<string> Create(int permits) => PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    /// <summary>Juftlik kaliti: login — <see cref="AuthEndpoints"/> dagi LoginKey bilan bir xil (trim + kichik harf).</summary>
    public static string Key(string? ip, string? login) => $"{ip ?? "unknown"}\n{login?.Trim().ToLowerInvariant() ?? ""}";

    /// <summary>Urinishga ruxsat; yo'q bo'lsa — qachon qayta urinish mumkin (soniya).</summary>
    public bool TryAcquire(string? ip, string? login, out TimeSpan retryAfter)
    {
        using var lease = _limiter.AttemptAcquire(Key(ip, login));
        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : TimeSpan.FromMinutes(1);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
