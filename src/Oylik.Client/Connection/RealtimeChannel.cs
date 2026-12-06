using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Core.Domain;

namespace Oylik.Client.Connection;

/// <summary>Real-time kanal holati (UI: 🟢 ulangan / 🟡 polling / 🔴 oflayn — sinxron natijasi bilan birga).</summary>
public enum RealtimeState
{
    /// <summary>O'chiq (sozlamada yoki server sozlanmagan) — faqat polling.</summary>
    Off,
    Connecting,
    Connected,
    /// <summary>Uzilgan — fon'da cheksiz qayta urinadi; shu paytda polling interval bilan ishlaydi.</summary>
    Disconnected,
}

/// <summary>Bosqich 4: server aloqasi ko'rsatkichi.</summary>
public enum SyncIndicator
{
    /// <summary>Server sozlanmagan.</summary>
    None,
    /// <summary>🟢 SignalR ulangan — o'zgarishlar darhol.</summary>
    Realtime,
    /// <summary>🟡 Server bor, real-time yo'q — polling.</summary>
    Polling,
    /// <summary>🔴 Server javob bermayapti.</summary>
    Offline,
    /// <summary>⚪ Ishga tushdi / manzil o'zgardi — birinchi javob kutilmoqda (desktop).</summary>
    Connecting,
    /// <summary>🟡 Server javob beradi, lekin agentning oxirgi sinxroni eskirgan (desktop, agent rejimi).</summary>
    Stale,
}

/// <summary>Ko'rsatkich hisobi (desktop va agent tray bir xil).</summary>
public static class SyncIndicators
{
    public static SyncIndicator Of(bool configured, bool connected, RealtimeState realtime) =>
        !configured ? SyncIndicator.None
        : !connected ? SyncIndicator.Offline
        : realtime == RealtimeState.Connected ? SyncIndicator.Realtime
        : SyncIndicator.Polling;
}

/// <summary>
/// Bosqich 4: serverning SignalR "turtki" hubiga ulanish (desktop va agent uchun bir xil, UI'siz). Ma'lumot tashilmaydi —
/// <see cref="Nudged"/> faqat "sinxron qil" degani. Uzilsa cheksiz qayta urinadi (<see cref="ForeverRetryPolicy"/>);
/// birinchi ulanish muvaffaqiyatsiz bo'lsa — keyingi <see cref="EnsureAsync"/> (polling muvaffaqiyatidan keyin) qayta uradi.
/// Hodisalar SignalR oqimida chaqiriladi — UI o'zi o'z oqimiga o'tkazadi.
/// </summary>
/// <param name="handler">Testlar uchun: manzil → HttpMessageHandler (TestServer); null — oddiy tarmoq.</param>
/// <param name="transports">Testlar uchun: masalan faqat LongPolling (TestServer WebSocket'siz); null — avtomatik.</param>
public sealed class RealtimeChannel(
    Func<string, HttpMessageHandler?>? handler = null,
    HttpTransportType? transports = null,
    Action<string>? log = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Action<string> _log = log ?? (_ => { });
    private HubConnection? _hub;
    private string? _key;
    private RealtimeState _state = RealtimeState.Off;

    private readonly object _stateLock = new();

    public RealtimeState State
    {
        get { lock (_stateLock) return _state; }
    }

    /// <summary>Server "o'zgarish bor" dedi.</summary>
    public event Action<SyncNudge>? Nudged;

    /// <summary>Holat o'zgardi (Connected — ulanish/qayta ulanish: chaqiruvchi to'liq catch-up sinxron qiladi).</summary>
    public event Action<RealtimeState, RealtimeState>? StateChanged;

    /// <summary>
    /// Ulanishni sozlamaga moslaydi: o'chiq/manzilsiz — yopadi; manzil yoki kalit o'zgargan — qayta quradi; uzilgan
    /// (qayta urinish tugagan yoki birinchi start o'tmagan) — darhol yana ulanadi ("polling javob oldi → hub'ni turtish").
    /// </summary>
    public async Task EnsureAsync(string? baseUrl, string? apiKey, bool enabled, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!enabled || baseUrl is null || apiKey is null)
            {
                await CloseAsync();
                SetState(RealtimeState.Off);
                return;
            }
            var key = $"{baseUrl}|{apiKey}";
            if (_hub is not null && _key == key)
            {
                if (_hub.State == HubConnectionState.Disconnected)
                    await StartAsync(_hub, ct);
                return;
            }
            await CloseAsync();
            _key = key;
            _hub = Build(baseUrl, apiKey);
            await StartAsync(_hub, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private HubConnection Build(string baseUrl, string apiKey)
    {
        var url = new Uri(new Uri(ServerClient.NormalizeUrl(baseUrl) + "/"), Api.Routes.SyncHub.TrimStart('/'));
        var hub = new HubConnectionBuilder()
            .WithUrl(url, o =>
            {
                o.AccessTokenProvider = () => Task.FromResult<string?>(apiKey); // header (Authorization: Bearer) — URL'da emas
                if (handler?.Invoke(baseUrl) is { } h)
                    o.HttpMessageHandlerFactory = _ => h;
                if (transports is { } t)
                    o.Transports = t;
            })
            .AddJsonProtocol(o =>
            {
                o.PayloadSerializerOptions.PropertyNamingPolicy = Api.Json.PropertyNamingPolicy;
                o.PayloadSerializerOptions.PropertyNameCaseInsensitive = Api.Json.PropertyNameCaseInsensitive;
                foreach (var c in Api.Json.Converters)
                    o.PayloadSerializerOptions.Converters.Add(c);
            })
            .WithAutomaticReconnect(new ForeverRetryPolicy())
            .Build();
        hub.On<SyncNudge>(SyncHubMethods.Nudge, n => Nudged?.Invoke(n));
        hub.Reconnecting += _ =>
        {
            SetState(RealtimeState.Disconnected);
            return Task.CompletedTask;
        };
        hub.Reconnected += _connectionId =>
        {
            // Qayta ulanishda server OnConnectedAsync'ni yangidan bajaradi (yangi ConnectionId → guruhga qayta qo'shiladi):
            // Connected faqat Ready javobidan keyin. Hodisa ichida kutilmaydi (SignalR ichki oqimini band qilmasin).
            _ = ReadyThenConnectedAsync(hub);
            return Task.CompletedTask;
        };
        hub.Closed += ex =>
        {
            if (ReferenceEquals(hub, _hub))
                SetState(RealtimeState.Disconnected);
            if (ex is not null)
                _log($"Real-time aloqa yopildi: {ex.Message}");
            return Task.CompletedTask;
        };
        return hub;
    }

    private async Task StartAsync(HubConnection hub, CancellationToken ct)
    {
        SetState(RealtimeState.Connecting);
        try
        {
            await hub.StartAsync(ct);
            await ReadyAsync(hub, ct);
            SetState(RealtimeState.Connected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            SetState(RealtimeState.Disconnected);
            _log($"Real-time ulanmadi: {ex.Message}");
        }
    }

    /// <summary>
    /// Server ulanishni guruhga qo'shib bo'lganini kutadi (<see cref="SyncHubMethods.Ready"/>: hub metodi OnConnectedAsync
    /// tugagach bajariladi). Usiz ulanish va guruhga qo'shilish orasidagi turtki yo'qolardi — klient faqat xavfsizlik ritmida
    /// (5 daq) bilib qolardi. Eski server (metod yo'q — <see cref="HubException"/>) — moslik uchun ulangan deb hisoblanadi.
    /// </summary>
    private async Task ReadyAsync(HubConnection hub, CancellationToken ct)
    {
        try
        {
            await hub.InvokeAsync(SyncHubMethods.Ready, ct);
        }
        catch (HubException ex)
        {
            _log($"Server Ready'ni bilmaydi (eski versiya) — guruh kutilmaydi: {ex.Message}");
        }
    }

    private async Task ReadyThenConnectedAsync(HubConnection hub)
    {
        try
        {
            await ReadyAsync(hub, CancellationToken.None);
            if (ReferenceEquals(hub, _hub) && hub.State == HubConnectionState.Connected)
                SetState(RealtimeState.Connected);
        }
        catch (Exception ex)
        {
            // Ulanish yana uzildi — Reconnecting/Closed holatni o'zi qo'yadi
            _log($"Real-time Ready xatosi: {ex.Message}");
        }
    }

    private async Task CloseAsync()
    {
        var hub = _hub;
        _hub = null;
        _key = null;
        if (hub is not null)
        {
            try
            {
                await hub.DisposeAsync();
            }
            catch (Exception ex)
            {
                _log($"Real-time yopishda xato: {ex.Message}");
            }
        }
    }

    private void SetState(RealtimeState state)
    {
        RealtimeState previous;
        lock (_stateLock)
        {
            previous = _state;
            if (previous == state)
                return;
            _state = state;
        }
        StateChanged?.Invoke(previous, state);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await CloseAsync();
            SetState(RealtimeState.Off);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Cheksiz qayta ulanish (standart <c>WithAutomaticReconnect</c> ~1 daqiqada taslim bo'ladi): 0, 2, 5, 10, 30 s,
/// keyin har 30 s — server soatlab o'chiq bo'lsa ham qaytganda o'zi ulanadi.
/// </summary>
public sealed class ForeverRetryPolicy : IRetryPolicy
{
    private static readonly TimeSpan[] Steps =
        [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
        Steps[(int)Math.Min(retryContext.PreviousRetryCount, Steps.Length - 1)];
}

/// <summary>
/// Bosqich 4: sinxron qachon (desktop va agent bir xil) — adaptiv polling + turtki debounce. Sof hisob, oqim/taymer
/// tutmaydi; kutish <see cref="WaitAsync"/> bilan (turtki kelsa uyg'onadi).
/// </summary>
public sealed class SyncPacer(TimeProvider? clock = null)
{
    /// <summary>SignalR ulangan paytdagi sekin "xavfsizlik" ritmi (turtki yo'qolgan bo'lsa ham catch-up).</summary>
    public static readonly TimeSpan SafetyInterval = TimeSpan.FromMinutes(5);

    /// <summary>Ketma-ket turtkilar bitta sinxronga yig'iladi.</summary>
    public static readonly TimeSpan NudgeDebounce = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _lock = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    /// <summary>Keyingi sinxron vaqti (shu vaqt yetganda — sinxron qilinadi).</summary>
    public DateTimeOffset NextSyncAt
    {
        get { lock (_lock) return _next; }
    }

    public bool IsDue => _clock.GetUtcNow() >= NextSyncAt;

    /// <summary>Polling oralig'i sozlamadan (chegaralangan).</summary>
    public static TimeSpan PollingInterval(AppSettings s) =>
        TimeSpan.FromSeconds(Math.Clamp(s.PollingIntervalSeconds, AppSettings.MinPollingSeconds, AppSettings.MaxPollingSeconds));

    /// <summary>
    /// Sinxrondan keyingi kutish: hub ulangan — sekin xavfsizlik ritmi (yoki «faqat uzilganda» o'chiq bo'lsa — interval);
    /// uzilgan/o'chiq — polling intervali. Polling o'chirilgan bo'lsa ham xavfsizlik ritmi qoladi (ma'lumot qotib qolmasin).
    /// </summary>
    public static TimeSpan NextDelay(AppSettings s, RealtimeState state)
    {
        var poll = PollingInterval(s);
        if (state == RealtimeState.Connected)
            return s.PollingEnabled && !s.PollingOnlyWhenDisconnected ? Min(poll, SafetyInterval) : SafetyInterval;
        return s.PollingEnabled ? poll : SafetyInterval;
    }

    /// <summary>Turtki sinxron talab qiladimi (voqea kursori allaqachon shu Seq'dan yangi bo'lsa — yo'q).</summary>
    public static bool Wants(SyncNudge nudge, long lastEventSeq) =>
        !(nudge.Topic == SyncTopic.Events && nudge.Seq is { } seq && seq <= lastEventSeq);

    /// <summary>Sinxron tugadi — keyingisi holatga qarab.</summary>
    public void Synced(AppSettings s, RealtimeState state) => Set(_clock.GetUtcNow() + NextDelay(s, state), force: true);

    /// <summary>Hozir sinxron (birinchi ishga tushish, qayta ulanish → catch-up, sozlama o'zgardi).</summary>
    public void Now() => Set(_clock.GetUtcNow(), force: false);

    /// <summary>Turtki: debounce bilan yaqinlashtiradi.</summary>
    public void Nudge() => Set(_clock.GetUtcNow() + NudgeDebounce, force: false);

    /// <summary>
    /// Holat o'zgardi: uzilgandan qayta ulandi — darhol catch-up (uzilish paytidagi turtkilar yo'qolgan); birinchi ulanish —
    /// hech narsa (u sinxrondan keyin ochiladi); uzildi — keyingi sinxron polling intervalidan kech bo'lmasin.
    /// </summary>
    public void StateChanged(AppSettings s, RealtimeState previous, RealtimeState state)
    {
        if (state == RealtimeState.Connected)
        {
            if (previous == RealtimeState.Disconnected)
                Now();
        }
        else if (state == RealtimeState.Disconnected)
            Set(_clock.GetUtcNow() + NextDelay(s, state), force: false);
    }

    /// <summary>Agent rejimida desktop: oxirgi sinxron shundan eski bo'lsa — "ulanmagan" (agent sekin ritmda ham sinxronlaydi).</summary>
    public static TimeSpan StaleAfter(AppSettings s) =>
        2 * Max(NextDelay(s, RealtimeState.Connected), NextDelay(s, RealtimeState.Disconnected)) + TimeSpan.FromSeconds(30);

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <param name="force">true — har doim o'rnatadi; false — faqat yaqinlashtiradi.</param>
    private void Set(DateTimeOffset at, bool force)
    {
        TaskCompletionSource wake;
        lock (_lock)
        {
            if (!force && at >= _next)
                return;
            _next = at;
            wake = _wake;
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        wake.TrySetResult();
    }

    /// <summary>Sinxron vaqti kelguncha yoki <paramref name="max"/> o'tguncha kutadi; jadval yaqinlashsa (turtki) uyg'onadi.</summary>
    public async Task WaitAsync(TimeSpan max, CancellationToken ct)
    {
        var until = _clock.GetUtcNow() + max;
        while (!ct.IsCancellationRequested)
        {
            Task wake;
            DateTimeOffset next;
            lock (_lock)
            {
                wake = _wake.Task;
                next = _next;
            }
            var now = _clock.GetUtcNow();
            var target = next < until ? next : until;
            if (target <= now)
                return;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(target - now, _clock, cts.Token);
            var done = await Task.WhenAny(delay, wake);
            cts.Cancel();
            if (done == delay)
            {
                try { await delay; }
                catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
                if (_clock.GetUtcNow() >= until)
                    return;
            }
        }
        ct.ThrowIfCancellationRequested();
    }
}
