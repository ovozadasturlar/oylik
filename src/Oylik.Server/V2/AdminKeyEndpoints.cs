using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.V2;

/// <summary>
/// B4 (4b-A): mashina kalitlari (desktop va agent) — ro'yxat va bekor qilish (docs/api-v2.md «Mashina kalitlari»; TZ §6.2: o'g'irlangan
/// noutbuk, almashtirilgan kompyuter). Kalitning o'zi hech qachon qaytarilmaydi. Bekor qilish qaytarib bo'lmaydi: kalit 401, sessiyalari
/// yopiladi, hub ulanishi uziladi. Joriy kalit (so'rov kelgan) — 409: Admin o'zini qulflab qo'ymasin.
/// </summary>
public static class AdminKeyEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet(ApiV2.Routes.AdminKeys, ListKeys).RequireUser(UserRole.Admin);
        app.MapPost(ApiV2.Routes.AdminKeys + "/{id:guid}/revoke", Revoke).RequireUser(UserRole.Admin);
    }

    private static ApiKeyDto ToDto(ApiKey k, Guid currentKeyId) =>
        new(k.Id, k.Name, k.Kind, k.CreatedAt, k.LastSeenAt, k.RevokedAt is not null, k.Id == currentKeyId);

    private static async Task<IResult> ListKeys(HttpContext http, ServerDb db)
    {
        var caller = V2Caller.Get(http);
        var keys = await db.ApiKeys.AsNoTracking().Where(k => k.InstallationId == caller.InstallationId).ToListAsync();
        return Results.Ok(keys.OrderBy(k => k.RevokedAt is not null).ThenBy(k => k.CreatedAt).Select(k => ToDto(k, caller.ApiKeyId)).ToList());
    }

    private static async Task<IResult> Revoke(Guid id, HttpContext http, ServerDb db, TimeProvider clock, HubConnections hub, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        var key = await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == id && k.InstallationId == caller.InstallationId);
        if (key is null)
            return V2Results.NotFound("Kalit topilmadi.");
        if (key.Id == caller.ApiKeyId)
            return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation,
                "Joriy kompyuter kalitini bekor qilib bo'lmaydi — boshqa kompyuterdan bajaring.");
        if (key.RevokedAt is not null)
            return Results.Ok(ToDto(key, caller.ApiKeyId)); // idempotent: takror so'rov — o'sha javob, audit takrorlanmaydi

        var now = clock.GetUtcNow();
        var revoked = await ApiKeyAuth.RevokeAsync(db, [id], now);
        foreach (var k in revoked)
            V2Audit.Add(db, caller, now, "ApiKey", k.Id, "Revoked", null, $"{k.Name} ({k.Kind})");
        await db.SaveChangesAsync();
        hub.AbortKeys(revoked.Select(k => k.Id));
        sync.Nudge(caller.InstallationId, SyncTopic.Users); // ro'yxat va sessiyalar boshqa Admin oynasida yangilansin
        var updated = revoked.SingleOrDefault() ?? key;
        return Results.Ok(ToDto(updated, caller.ApiKeyId));
    }
}
