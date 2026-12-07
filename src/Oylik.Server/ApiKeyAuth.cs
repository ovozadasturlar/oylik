using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Oylik.Server;

/// <summary>
/// B4 (4b-A): mashina kalitlari (X-Api-Key) — topish, oxirgi ko'rinish va bekor qilish. Kalitni tekshiradigan HAMMA yo'l
/// (<see cref="AuthFilter"/>, <see cref="V2.V2AuthFilter"/>, login, hub) shu yerdan oladi: bekor qilingan kalit noto'g'ri kalit kabi 401.
/// </summary>
public static class ApiKeyAuth
{
    /// <summary>LastSeenAt har so'rovda emas — daqiqada bir marta yoziladi.</summary>
    public static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(1);

    /// <summary>Faol (bekor qilinmagan) kalit yoki null. Kuzatilmaydi (AsNoTracking).</summary>
    public static Task<ApiKey?> FindActiveAsync(ServerDb db, string rawKey)
    {
        var hash = Secrets.Hash(rawKey);
        return db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.KeyHash == hash && k.RevokedAt == null);
    }

    /// <summary>Oxirgi ko'rinish (kuzatilmagan kalit uchun — to'g'ridan UPDATE, boshqa o'zgarishlarga aralashmaydi).</summary>
    public static async Task TouchAsync(ServerDb db, ApiKey key, DateTimeOffset now)
    {
        if (key.LastSeenAt is { } seen && now - seen < TouchEvery)
            return;
        key.LastSeenAt = now;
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

    public void AbortKeys(IEnumerable<Guid> apiKeyIds)
    {
        foreach (var id in apiKeyIds)
            if (_byKey.TryRemove(id, out var set))
                foreach (var context in set.Values)
                    context.Abort();
    }
}
