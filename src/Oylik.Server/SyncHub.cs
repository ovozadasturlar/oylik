using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;

namespace Oylik.Server;

/// <summary>
/// Bosqich 4: real-time "turtki" huby (nudge-then-sync). Ma'lumot tashilmaydi — server o'rnatma guruhiga
/// <see cref="SyncHubMethods.Nudge"/> yuboradi, klient odatdagi HTTP kursor-sinxronini ishga tushiradi.
/// Ulanish <see cref="SyncHubAuth"/> middleware'idan o'tgan (ApiKey → o'rnatma). Klientdan chaqiriladigan yagona metod —
/// <see cref="Ready"/> (ma'lumotsiz).
/// </summary>
public sealed class SyncHub(HubConnections connections) : Hub
{
    public static string GroupOf(Guid installationId) => installationId.ToString("N");

    public override async Task OnConnectedAsync()
    {
        if (Context.GetHttpContext()?.Items[typeof(Caller)] is not Caller caller)
        {
            Context.Abort(); // middleware'siz kelgan bo'lsa (bo'lmasligi kerak)
            return;
        }
        // B4 (4b-A): kalit bekor qilinsa shu ulanish uziladi
        if (caller.ApiKeyId is { } keyId)
        {
            Context.Items[typeof(Caller)] = caller;
            connections.Add(keyId, Context);
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupOf(caller.InstallationId));
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items[typeof(Caller)] is Caller { ApiKeyId: { } keyId })
            connections.Remove(keyId, Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// <see cref="SyncHubMethods.Ready"/>: SignalR hub metodlarini <see cref="OnConnectedAsync"/> tugagandan keyingina bajaradi —
    /// javob kelgan payt ulanish guruhda, shundan keyingi har turtki klientga yetadi. Klient «ulangan» holatini shunda qo'yadi.
    /// </summary>
    public Task Ready() => Task.CompletedTask;
}

/// <summary>
/// Hub yo'li (negotiate va ulanish) uchun autentifikatsiya: ApiKey <c>access_token</c> query'da (brauzer/SSE) yoki
/// <c>Authorization: Bearer</c> sarlavhasida (.NET SignalR klienti). Faqat desktop/agent kalitlari; noto'g'ri — 401.
/// </summary>
public static class SyncHubAuth
{
    public static void UseSyncHubAuth(this WebApplication app) =>
        app.UseWhen(http => http.Request.Path.StartsWithSegments(Api.Routes.SyncHub), branch => branch.Use(async (http, next) =>
        {
            var token = http.Request.Query["access_token"].ToString();
            if (token.Length == 0 && http.Request.Headers.Authorization.ToString() is { } auth
                && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                token = auth["Bearer ".Length..].Trim();

            Caller? caller = null;
            if (token.Length > 0)
            {
                var db = http.RequestServices.GetRequiredService<ServerDb>();
                // B4 (4b-A): bekor qilingan kalit — 401
                if (await ApiKeyAuth.FindActiveAsync(db, token) is { } key)
                    caller = new Caller(key.InstallationId, null, key.Kind, key.Id);
            }
            if (caller is null)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            http.Items[typeof(Caller)] = caller;
            await next(http);
        }));
}

/// <summary>Endpointlardan o'rnatma guruhiga turtki. Best-effort: kutilmaydi, xato faqat loglanadi — so'rov buzilmaydi.</summary>
public sealed class SyncNotifier(IHubContext<SyncHub> hub, ILogger<SyncNotifier> log)
{
    public void Nudge(Guid installationId, SyncTopic topic, long? seq = null, Guid? id = null)
    {
        Task send;
        try
        {
            send = hub.Clients.Group(SyncHub.GroupOf(installationId)).SendAsync(SyncHubMethods.Nudge, new SyncNudge(topic, seq, id));
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "SignalR turtki yuborilmadi ({Topic})", topic);
            return;
        }
        _ = send.ContinueWith(t => log.LogWarning(t.Exception, "SignalR turtki yuborilmadi ({Topic})", topic),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }
}
