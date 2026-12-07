using System.Globalization;
using System.Threading.RateLimiting;

namespace Oylik.Server;

/// <summary>
/// B4 (N1): juftlash (telefon) va JOIN kodlarini taxmin qilishdan himoya — IP bo'yicha emas, so'rov TANASIDAGI InstallationId bo'yicha
/// (Docker Desktop'da LAN va tunnel so'rovlari bitta shlyuz IP'sidan ko'rinadi: IP limiti hammani bloklardi).
/// <para>
/// Mavjud o'rnatmaga urinish kod tekshiruvidan OLDIN atomik band qilinadi (<see cref="TryReserve"/>): bir oynada (<see cref="Window"/>)
/// o'rnatmaga ko'pi bilan <see cref="PermitsSetting"/> ta kod tekshiruvi — bajarilayotgan (parallel) urinishlar ham sanaladi.
/// Muvaffaqiyatli urinish o'sha oynada qaytariladi (<see cref="Succeeded"/>) — sanalmaydi; xato (noto'g'ri, ishlatilgan, muddati o'tgan,
/// turi boshqa kod) band qilingancha qoladi. Kod 10 daqiqa yashaydi — ≤ 50 taxmin, 6 xonali kodda ehtimol juda kichik.
/// Hisoblagich xotirada, <see cref="TimeProvider"/> bilan (server qayta ishga tushsa — nol); faqat MAVJUD o'rnatmalar uchun yoziladi
/// (band qilish o'rnatma tekshiruvidan keyin), eskirgan oynalar daqiqada bir tozalanadi — tasodifiy GUID xotirani o'stirmaydi.
/// </para>
/// <para>
/// Noma'lum InstallationId — bitta qo'pol umumiy chegara (<see cref="UnknownPermitsSetting"/>; kod jadvali so'ralmaydi, faqat
/// o'rnatma bor-yo'qligi). InstallationId'siz juftlash (qo'lda kiritish) — IP bo'yicha (<see cref="PermitsSetting"/>) VA umumiy chegara
/// (<see cref="ManualPermitsSetting"/>; ko'p IP / IPv6 aylantirish bilan ham cheksiz emas), ikkalasi kod qidiruvidan oldin, har urinish
/// sanaladi. Bu limitlar — real vaqt oynasi (RateLimiter), bo'sh bo'limlar o'zi tozalanadi.
/// </para>
/// <para>
/// Hammasidan OLDIN — jarayon bo'yicha parallel cheklov (<see cref="TryEnter"/>, JOIN + juftlash birga, <see cref="ConcurrencySetting"/>):
/// har anonim so'rov limitdan oldin bazaga boradi (o'rnatma bor-yo'qligi) — to'lqin DB hovuzini PG ulanish chegarasidan oshirib, butun
/// serverni 500 ga tushirardi. To'lsa — navbatsiz, DB'siz darhol 429 (Retry-After 1).
/// </para>
/// </summary>
public sealed class CodeAttemptLimiter(IConfiguration config, TimeProvider clock) : IDisposable
{
    public const string PermitsSetting = "Oylik:PairPermitsPerMinute";
    public const string UnknownPermitsSetting = "Oylik:UnknownInstallationPermitsPerMinute";
    public const string ManualPermitsSetting = "Oylik:ManualPairPermitsPerMinute";
    public const string ConcurrencySetting = "Oylik:CodeAttemptConcurrency";
    public const int DefaultPermits = 5;
    public const int DefaultUnknownPermits = 60;
    public const int DefaultManualPermits = 60;
    public const int DefaultConcurrency = 16;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public const string PairScope = "pair";
    public const string JoinScope = "join";

    /// <summary>Band qilish: qaysi hisob va qaysi oynada — qaytarish faqat o'sha oynada.</summary>
    public readonly record struct Reservation(string Key, DateTimeOffset WindowStart);

    private sealed class Bucket(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; } = start;
        public int Count { get; set; }
    }

    private readonly int _permits = Math.Max(1, config.GetValue(PermitsSetting, DefaultPermits));
    // Faqat Wait(0) — kutish dastagi yaratilmaydi; Dispose qilinmaydi (to'xtash paytida qaytarilayotgan joy xato bermasin)
    private readonly SemaphoreSlim _inFlight = new(Math.Max(1, config.GetValue(ConcurrencySetting, DefaultConcurrency)));
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Bucket> _attempts = new();
    private DateTimeOffset _sweptAt = DateTimeOffset.MinValue;

    private readonly PartitionedRateLimiter<string> _ip = Create(config.GetValue(PermitsSetting, DefaultPermits));
    private readonly PartitionedRateLimiter<string> _unknown = Create(config.GetValue(UnknownPermitsSetting, DefaultUnknownPermits));
    private readonly PartitionedRateLimiter<string> _manual = Create(config.GetValue(ManualPermitsSetting, DefaultManualPermits));

    private static PartitionedRateLimiter<string> Create(int permits) => PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, permits), Window = Window, QueueLimit = 0 }));

    /// <summary>
    /// Bir vaqtda bajarilayotgan JOIN/juftlash so'rovlari uchun joy (handler'ning eng boshida, DB'dan oldin; <c>using</c> bilan qaytariladi).
    /// null — joy yo'q: <see cref="Busy"/>.
    /// </summary>
    public IDisposable? TryEnter() => _inFlight.Wait(0) ? new Slot(_inFlight) : null;

    private sealed class Slot(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }

    /// <summary>
    /// Mavjud o'rnatmaga (shu yo'lda) bitta kod tekshiruvini band qiladi — kod tekshiruvidan OLDIN chaqiriladi. Oynada band qilinganlar
    /// chegarada bo'lsa — rad (qachon qayta urinish mumkin).
    /// </summary>
    public bool TryReserve(string scope, Guid installationId, out Reservation reservation, out TimeSpan retryAfter)
    {
        var key = $"{scope}:{installationId}";
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            Sweep(now);
            if (!_attempts.TryGetValue(key, out var bucket) || Expired(bucket, now))
                _attempts[key] = bucket = new Bucket(now);
            if (bucket.Count >= _permits)
            {
                reservation = default;
                retryAfter = bucket.Start + Window - now;
                return false;
            }
            bucket.Count++;
            reservation = new Reservation(key, bucket.Start);
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    /// <summary>Kod to'g'ri, ulanish yakunlandi — band qilish qaytariladi (faqat o'sha oyna hali davom etsa).</summary>
    public void Succeeded(Reservation reservation)
    {
        lock (_gate)
        {
            if (_attempts.TryGetValue(reservation.Key, out var bucket) && bucket.Start == reservation.WindowStart && bucket.Count > 0)
                bucket.Count--;
        }
    }

    private static bool Expired(Bucket bucket, DateTimeOffset now) => now - bucket.Start >= Window || now < bucket.Start;

    /// <summary>Eskirgan oynalar — daqiqada bir marta (lock ichida).</summary>
    private void Sweep(DateTimeOffset now)
    {
        if (now - _sweptAt < Window && now >= _sweptAt)
            return;
        _sweptAt = now;
        foreach (var key in _attempts.Where(a => Expired(a.Value, now)).Select(a => a.Key).ToList())
            _attempts.Remove(key);
    }

    /// <summary>Noma'lum InstallationId bilan urinish — umumiy hisobga (juftlash va JOIN birga).</summary>
    public bool TryUnknown(out TimeSpan retryAfter) => Check(_unknown, "unknown", out retryAfter);

    /// <summary>InstallationId'siz juftlash: avval IP bo'yicha, so'ng umumiy chegara (IP limitidan o'tmagan urinish umumiy hisobni yemaydi).</summary>
    public bool TryManual(string? ip, out TimeSpan retryAfter) =>
        Check(_ip, $"{PairScope}:{ip ?? "unknown"}", out retryAfter) && Check(_manual, "manual", out retryAfter);

    private static bool Check(PartitionedRateLimiter<string> limiter, string key, out TimeSpan retryAfter)
    {
        using var lease = limiter.AttemptAcquire(key, 1);
        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : Window;
        return lease.IsAcquired;
    }

    /// <summary>Parallel cheklov to'la — 429, bir soniyadan keyin qayta.</summary>
    public static IResult Busy(HttpContext http) => Rejected(http, TimeSpan.FromSeconds(1));

    /// <summary>Rad javobi — limiter middleware'i kabi kodsiz 429 + Retry-After.</summary>
    public static IResult Rejected(HttpContext http, TimeSpan retryAfter)
    {
        http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    public void Dispose()
    {
        _ip.Dispose();
        _unknown.Dispose();
        _manual.Dispose();
    }
}
