using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;

namespace Oylik.Server;

/// <summary>
/// B4 (4b-A): mashina kalitlari (X-Api-Key) — topish, oxirgi ko'rinish va bekor qilish. Kalitni tekshiradigan HAMMA yo'l
/// (<see cref="AuthFilter"/>, <see cref="V2.V2AuthFilter"/>, login, hub) shu yerdan oladi: bekor qilingan kalit noto'g'ri kalit kabi 401.
/// </summary>
public static class ApiKeyAuth
{
    /// <summary>LastSeenAt har so'rovda emas — daqiqada bir marta yoziladi.</summary>
    public static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 0.3.4: shundan ortiq jim kalit «oflayn» (desktop «Kompyuterlar» — <c>ComputerRowV2.OnlineWithin</c> bilan bir xil, testda
    /// tekshiriladi). Kalit birinchi marta yoki oflayndan keyin qayta ko'ringanda o'rnatmaga <see cref="SyncTopic.Devices"/> turtkisi —
    /// ro'yxat sahifaga qaytilmasdan yangilanadi (yangi agent «hali ulanmagan»da qolib ketmaydi).
    /// </summary>
    public static readonly TimeSpan OnlineWithin = TimeSpan.FromMinutes(3);

    /// <summary>Faol (bekor qilinmagan) kalit yoki null. Kuzatilmaydi (AsNoTracking).</summary>
    public static Task<ApiKey?> FindActiveAsync(ServerDb db, string rawKey)
    {
        var hash = Secrets.Hash(rawKey);
        return db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.KeyHash == hash && k.RevokedAt == null);
    }

    /// <summary>
    /// Oxirgi ko'rinish (kuzatilmagan kalit uchun — to'g'ridan UPDATE, boshqa o'zgarishlarga aralashmaydi). 0.3.4: birinchi aloqa yoki
    /// <see cref="OnlineWithin"/>dan ortiq jimlikdan keyin — <paramref name="sync"/> bo'lsa Devices turtkisi; har daqiqalik yozuvda emas.
    /// </summary>
    public static async Task TouchAsync(ServerDb db, ApiKey key, DateTimeOffset now, SyncNotifier? sync = null)
    {
        if (key.LastSeenAt is { } seen && now - seen < TouchEvery)
            return;
        var away = now - OnlineWithin;
        var returning = key.LastSeenAt is not { } last || last < away;
        key.LastSeenAt = now;
        if (returning && sync is not null)
        {
            // Shart bilan UPDATE: «qaytish»ni bitta so'rov yozadi — parallel so'rovlar turtkini takrorlamaydi
            if (await db.ApiKeys.Where(k => k.Id == key.Id && (k.LastSeenAt == null || k.LastSeenAt < away))
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastSeenAt, now)) > 0)
                sync.Nudge(key.InstallationId, SyncTopic.Devices);
            return;
        }
        await db.ApiKeys.Where(k => k.Id == key.Id).ExecuteUpdateAsync(s => s.SetProperty(k => k.LastSeenAt, now));
    }

    /// <summary>
    /// Kalitlarni bekor qiladi (kuzatiladi — SaveChanges chaqiruvchida) va ularning ochiq sessiyalarini yopadi. Allaqachon bekor qilingani
    /// o'tkaziladi. Qaytaradi: shu chaqiruvda bekor qilinganlar (audit va hub uzish uchun).
    /// </summary>
    public static async Task<List<ApiKey>> RevokeAsync(ServerDb db, IReadOnlyCollection<Guid> keyIds, DateTimeOffset now)
    {
        var keys = await db.ApiKeys.Where(k => keyIds.Contains(k.Id) && k.RevokedAt == null).ToListAsync();
        if (keys.Count == 0)
            return keys;
        var ids = keys.Select(k => k.Id).ToList();
        foreach (var key in keys)
            key.RevokedAt = now;
        foreach (var session in await db.Sessions.Where(s => s.ApiKeyId != null && ids.Contains(s.ApiKeyId.Value) && s.RevokedAt == null).ToListAsync())
            session.RevokedAt = now;
        return keys;
    }
}

/// <summary>
/// B4 (4b-A): hub ulanishlari kalit bo'yicha — kalit bekor qilinsa o'sha kalitning ochiq ulanishlari uziladi (<see cref="AbortKeys"/>).
/// Faqat shu server jarayonidagi ulanishlar (CLI alohida jarayon — u bekor qilgan kalit hubga qayta ulana olmaydi, ochig'i turtki
/// olishda davom etadi; bekor qilingan o'rnatmaga yozuv yo'q).
/// </summary>
public sealed class HubConnections
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, HubCallerContext>> _byKey = new();

    public void Add(Guid apiKeyId, HubCallerContext context) =>
        _byKey.GetOrAdd(apiKeyId, _ => new())[context.ConnectionId] = context;

    public void Remove(Guid apiKeyId, string connectionId)
    {
        if (_byKey.TryGetValue(apiKeyId, out var set))
            set.TryRemove(connectionId, out _);
    }

    public int Count(Guid apiKeyId) => _byKey.TryGetValue(apiKeyId, out var set) ? set.Count : 0;

    /// <summary>0.3.4: hozir kamida bitta ochiq ulanishi bor kalitlar (<see cref="HubPresenceWatcher"/>).</summary>
    public List<Guid> ConnectedKeys() => _byKey.Where(x => !x.Value.IsEmpty).Select(x => x.Key).ToList();

    public void AbortKeys(IEnumerable<Guid> apiKeyIds)
    {
        foreach (var id in apiKeyIds)
            if (_byKey.TryRemove(id, out var set))
                foreach (var context in set.Values)
                    context.Abort();
    }
}

/// <summary>
/// 0.3.4: hub (SignalR) orqali ulangan kalit so'rovsiz ham «aloqada» — bo'sh turgan desktop serverga so'rov yubormaydi (o'zgarishni hub
/// turtkisidan biladi), shuning uchun ochiq ulanishi bor kalitning <see cref="ApiKey.LastSeenAt"/>'i fonda yangilanadi (har
/// <see cref="IntervalSecondsSetting"/>, sukut 30 s; yozuv kalitga daqiqada bir marta — <see cref="ApiKeyAuth.TouchEvery"/>). Desktop
/// «Kompyuterlar»da onlayn/oflayn shundan (agent har 3 s so'rov yuboradi — o'zi ham yangilanadi).
/// </summary>
public sealed class HubPresenceWatcher(HubConnections hub, IServiceScopeFactory scopes, TimeProvider clock, IConfiguration config,
    SyncNotifier sync, ILogger<HubPresenceWatcher> log) : BackgroundService
{
    public const string IntervalSecondsSetting = "Oylik:PresenceSeconds";

    private readonly TimeSpan _interval = TimeSpan.FromSeconds(Math.Max(1, config.GetValue(IntervalSecondsSetting, 30)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await TouchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Hub ulanishlari bo'yicha oxirgi aloqani yozib bo'lmadi");
            }
        }
    }

    /// <summary>
    /// Ochiq ulanishi bor, bekor qilinmagan kalitlar — LastSeenAt eskirgan bo'lsa hozirgi vaqt. Birinchi aloqa yoki oflayndan qaytgan
    /// (<see cref="ApiKeyAuth.OnlineWithin"/>dan ortiq jim) kalitlar o'rnatmalariga Devices turtkisi.
    /// </summary>
    public async Task TouchAsync(CancellationToken ct)
    {
        var keys = hub.ConnectedKeys();
        if (keys.Count == 0)
            return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        var now = clock.GetUtcNow();
        var stale = now - ApiKeyAuth.TouchEvery;
        var away = now - ApiKeyAuth.OnlineWithin;
        var returning = await db.ApiKeys.AsNoTracking()
            .Where(k => keys.Contains(k.Id) && k.RevokedAt == null && (k.LastSeenAt == null || k.LastSeenAt < away))
            .Select(k => k.InstallationId).Distinct().ToListAsync(ct);
        await db.ApiKeys.Where(k => keys.Contains(k.Id) && k.RevokedAt == null && (k.LastSeenAt == null || k.LastSeenAt <= stale))
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastSeenAt, now), ct);
        foreach (var installationId in returning)
            sync.Nudge(installationId, SyncTopic.Devices);
    }
}
