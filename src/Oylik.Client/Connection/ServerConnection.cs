using System.Net.Http;
using Oylik.Contracts;

namespace Oylik.Client.Connection;

/// <summary>Hozir qaysi manzil orqali ulangan.</summary>
public enum ServerRoute
{
    None,
    /// <summary>Lokal manzil (Wi-Fi/LAN) — asosiy.</summary>
    Local,
    /// <summary>Global manzil (internet orqali) — zaxira.</summary>
    Global,
}

/// <summary>6.1: manzil boshqa serverga tegishli (health'dagi serverId eslab qolinganidan boshqa yoki yo'q) — unga hech narsa yuborilmaydi.</summary>
public sealed class ServerIdentityException(string url, Guid? expected, Guid? actual)
    : Exception($"Manzil boshqa serverga tegishli: {url}")
{
    public string Url { get; } = url;
    public Guid? Expected { get; } = expected;
    public Guid? Actual { get; } = actual;
}

/// <summary><see cref="ServerConnection"/> sozlamalari va callback'lari (desktop va agent bir xil ulaydi).</summary>
public sealed class ServerConnectionOptions
{
    /// <summary>Eslab qolingan server ID (sozlamadan). null — hali bilinmaydi: birinchi muvaffaqiyatli health ID'si eslab qolinadi.</summary>
    public Guid? KnownServerId { get; init; }

    /// <summary>Server ID birinchi marta bilindi — sozlamaga saqlang.</summary>
    public Func<Guid, Task>? OnServerIdLearned { get; init; }

    /// <summary>LAN qidiruvi lokal serverni yangi manzilda topdi (<c>http://ip:port</c>) — sozlamaga saqlang.</summary>
    public Func<string, Task>? OnLocalUrlFound { get; init; }

    /// <summary>LAN qidiruvi; null — qidirilmaydi.</summary>
    public ServerDiscovery? Discovery { get; init; }

    /// <summary>Log (ixtiyoriy): yo'l almashuvi, topilgan manzil, o'lik manzil.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>v2: foydalanuvchi sessiyasi (Bearer) — har so'rovda o'qiladi.</summary>
    public Func<string?>? Bearer { get; init; }
}

/// <summary>
/// 6.1: bitta server, ikki manzil — lokal (asosiy) va global (zaxira, ixtiyoriy); ApiKey bitta. Desktop va agent umumiy.
/// <list type="bullet">
/// <item>Sessiyadagi birinchi tanlov (ikkala manzil bor): ikkalasiga BIR VAQTDA health — lokal tirik va ID mos → lokal, aks holda
/// global; kutish max(lokal, global), yig'indi emas.</item>
/// <item>So'rov lokalga. Ulanish UMUMAN o'rnatilmasa (<see cref="IsConnectFailure"/>) yoki lokal boshqa server bo'lsa — global
/// avval health bilan tekshiriladi (tirik + ID mos), so'ng SHU so'rov bir marta globalga; keyingilar globalda (yopishqoq).</item>
/// <item>Globalda turganda lokal har <see cref="Api.PrimaryRecheckInterval"/> fonda BITTA health bilan tekshiriladi
/// (<see cref="RecheckPrimaryAsync"/>); so'rovlar lokalga umuman urinmaydi.</item>
/// <item>Serverga yetib borib uzilgan so'rov (HttpClient.Timeout, uzilish, 5xx) takrorlanmaydi — xato qaytadi, <see cref="Route"/> = None.</item>
/// <item>Kimlik: manzilga kalit/kod/voqea yuborishdan oldin sessiyada bir marta health — ID mos kelmasa manzil o'lik.</item>
/// <item>Lokal IP javob bermasa — LAN qidiruvi fonda (<see cref="ServerDiscovery"/>, 5 daqiqada bir marta); domen lokal almashtirilmaydi.</item>
/// </list>
/// </summary>
public sealed class ServerConnection : IDisposable
{
    private readonly TimeProvider _clock;
    private readonly Func<string, HttpClient?>? _http;
    private readonly ServerConnectionOptions _options;
    private readonly HashSet<string> _verified = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private ServerRoute _preferred;
    private ITimer? _recheckTimer;
    private int _rechecking;
    private int? _lanPort;
    private bool _initialChosen;
    private bool _disposed;

    /// <param name="http">Testlar uchun: manzil → HttpClient; null — umumiy HttpClient (ConnectTimeout = <see cref="Api.ConnectTimeout"/>).</param>
    public ServerConnection(string? localUrl, string? globalUrl, string? apiKey, TimeProvider? clock = null,
        Func<string, HttpClient?>? http = null, ServerConnectionOptions? options = null)
    {
        LocalUrl = Normalize(localUrl);
        GlobalUrl = Normalize(globalUrl);
        if (LocalUrl is null && GlobalUrl is null)
            throw new ArgumentException("Kamida bitta manzil kerak.");
        ApiKey = apiKey;
        _clock = clock ?? TimeProvider.System;
        _http = http;
        _options = options ?? new ServerConnectionOptions();
        KnownServerId = _options.KnownServerId;
        _preferred = LocalUrl is not null ? ServerRoute.Local : ServerRoute.Global;
    }

    /// <summary>Lokal manzil — LAN qidiruvi topsa almashadi (faqat IP literal bo'lsa).</summary>
    public string? LocalUrl { get; private set; }
    public string? GlobalUrl { get; private set; }
    public string? ApiKey { get; }

    /// <summary>Eslab qolingan yoki shu sessiyada bilingan server ID.</summary>
    public Guid? KnownServerId { get; private set; }

    /// <summary>Oxirgi muvaffaqiyatli so'rov qaysi manzil orqali bo'lgan; xato bo'lsa — None.</summary>
    public ServerRoute Route { get; private set; }

    /// <summary>Yo'l (lokal ↔ global) almashdi yoki lokal manzil yangilandi — real-time hub tirik manzil bilan qayta qurilsin.</summary>
    public event Action<ServerRoute>? RouteChanged;

    /// <summary>Tirik (keyingi so'rov boradigan) manzil — real-time hub shu bilan ulanadi.</summary>
    public string HubBaseUrl => UrlOf(Route != ServerRoute.None ? Route : _preferred)!;

    /// <summary>Keyingi so'rov qaysi manzilga boradi (yopishqoq tanlov).</summary>
    public ServerRoute Preferred => _preferred;

    private static string? Normalize(string? url) => string.IsNullOrWhiteSpace(url) ? null : ServerClient.NormalizeUrl(url);

    private string? UrlOf(ServerRoute route) => route == ServerRoute.Local ? LocalUrl : route == ServerRoute.Global ? GlobalUrl : null;

    public ServerClient Client(ServerRoute route)
    {
        var url = UrlOf(route) ?? throw new InvalidOperationException($"{route} manzil sozlanmagan.");
        return new ServerClient(url, ApiKey, _http?.Invoke(url), _options.Bearer);
    }

    private ServerClient AnonymousClient(string url) => new(url, null, _http?.Invoke(url));

    // ---------- Xato tasnifi ----------

    /// <summary>
    /// Ulanish UMUMAN o'rnatilmadi: rad etildi / DNS / TLS (HttpRequestError) yoki ulanish timeout'i (SocketsHttpHandler
    /// ConnectTimeout → TaskCanceledException ichida ichki xatosiz TimeoutException; so'rov tokeni bekor qilinmagan).
    /// FAQAT shular zaxiraga o'tish sababi; HttpClient.Timeout (TimeoutException ichida yana xato bor), uzilish, 5xx — emas.
    /// </summary>
    public static bool IsConnectFailure(Exception ex, CancellationToken ct = default) => ex switch
    {
        HttpRequestException h => h.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
            or HttpRequestError.SecureConnectionError,
        TaskCanceledException t when !ct.IsCancellationRequested => t.InnerException is TimeoutException { InnerException: null },
        _ => false,
    };

    // ---------- So'rov ----------

    /// <summary>So'rovni tirik manzil orqali bajaradi (yo'naltirish qoidalari — sinf izohida).</summary>
    public async Task<T> RunAsync<T>(Func<ServerClient, Task<T>> action, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialChosen && LocalUrl is not null && GlobalUrl is not null && _preferred == ServerRoute.Local && Route == ServerRoute.None)
        {
            try
            {
                await ChooseInitialRouteAsync(ct);
            }
            catch
            {
                Route = ServerRoute.None;
                throw;
            }
        }
        var route = _preferred;
        var other = route == ServerRoute.Local ? ServerRoute.Global : ServerRoute.Local;
        try
        {
            return await ExecuteAsync(route, action, ct);
        }
        catch (Exception ex) when (UrlOf(other) is not null && (IsConnectFailure(ex, ct) || ex is ServerIdentityException))
        {
            Route = ServerRoute.None;
            _options.Log?.Invoke($"Server: {UrlOf(route)} ulanmadi ({ex.GetType().Name}) — {UrlOf(other)} tekshirilmoqda");
            if (route == ServerRoute.Local)
                StartDiscoveryInBackground(); // router IP almashtirgan bo'lishi mumkin
        }
        catch (Exception ex)
        {
            Route = ServerRoute.None;
            if (route == ServerRoute.Local && GlobalUrl is null && (IsConnectFailure(ex, ct) || ex is ServerIdentityException)
                && await TryDiscoverAsync(force: false, ct) && UrlOf(ServerRoute.Local) is not null)
                return await ExecuteAsync(ServerRoute.Local, action, ct); // global yo'q — topilgan lokal bilan bir marta
            throw;
        }

        // Zaxiraga o'tish: avval tekshiriladi (tirik + ID mos), so'ng SHU so'rov bir marta
        _verified.Remove(UrlOf(other)!);
        try
        {
            var result = await ExecuteAsync(other, action, ct);
            SetPreferred(other);
            return result;
        }
        catch
        {
            Route = ServerRoute.None;
            throw;
        }
    }

    public Task RunAsync(Func<ServerClient, Task> action, CancellationToken ct = default) =>
        RunAsync(async c => { await action(c); return true; }, ct);

    private async Task<T> ExecuteAsync<T>(ServerRoute route, Func<ServerClient, Task<T>> action, CancellationToken ct)
    {
        await EnsureIdentityAsync(UrlOf(route)!, ct);
        var result = await action(Client(route));
        Route = route;
        return result;
    }

    // ---------- Kimlik ----------

    /// <summary>
    /// Sessiyada bir marta: health → ID tekshiruvi. Eslab qolingan ID bor va javob boshqa/ID'siz — <see cref="ServerIdentityException"/>
    /// (manzil o'lik, kalit yuborilmaydi). ID bilinmasa — birinchi ID eslab qolinadi (callback); ID'siz eski server faqat shunda qabul.
    /// </summary>
    /// <summary>
    /// Sessiyadagi BIRINCHI yo'l tanlovi (ikkala manzil sozlangan): ikkala manzilga BIR VAQTDA health — kutish
    /// max(lokal, global), yig'indi emas. Lokal tirik va ID mos → Local; aks holda global tirik va ID mos → Global (yopishqoq,
    /// fon tekshiruvi). Ikkalasi ham bo'lmasa — xato (kimlik xatosi ustun), keyingi so'rovda yana parallel tanlanadi.
    /// </summary>
    private async Task ChooseInitialRouteAsync(CancellationToken ct)
    {
        _initialChosen = true;
        string local = LocalUrl!, global = GlobalUrl!;
        var localProbe = TryHealthAsync(local, ct);
        var globalProbe = TryHealthAsync(global, ct); // lokal tirik bo'lsa ham tugaydi (xatolari ichida ushlanadi)

        var (localHealth, localError) = await localProbe;
        if (localHealth is not null)
        {
            try
            {
                await AcceptIdentityAsync(local, localHealth);
                return; // Local
            }
            catch (ServerIdentityException ex)
            {
                localError = ex;
            }
        }

        var (globalHealth, globalError) = await globalProbe;
        if (globalHealth is not null)
        {
            try
            {
                await AcceptIdentityAsync(global, globalHealth);
                _options.Log?.Invoke($"Server: {local} ulanmadi ({localError?.GetType().Name}) — boshidan zaxira manzil");
                SetPreferred(ServerRoute.Global);
                if (localError is not ServerIdentityException)
                    StartDiscoveryInBackground(); // router IP almashtirgan bo'lishi mumkin
                return;
            }
            catch (ServerIdentityException ex)
            {
                globalError = ex;
            }
        }

        _initialChosen = false; // hech qaysi ishlamadi — yo'l hali tanlanmagan
        throw (localError as ServerIdentityException) ?? (globalError as ServerIdentityException) ?? localError ?? globalError!;
    }

    private async Task<(HealthResponse? Health, Exception? Error)> TryHealthAsync(string url, CancellationToken ct)
    {
        try
        {
            return (await AnonymousClient(url).HealthAsync(ct), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or ServerException or System.Text.Json.JsonException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (null, ex);
        }
    }

    private async Task EnsureIdentityAsync(string url, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_verified.Contains(url))
                return;
        }
        var health = await AnonymousClient(url).HealthAsync(ct);
        await AcceptIdentityAsync(url, health);
    }

    private async Task AcceptIdentityAsync(string url, HealthResponse health)
    {
        if (KnownServerId is { } known)
        {
            if (health.ServerId != known)
            {
                _options.Log?.Invoke($"Server: {url} boshqa serverga tegishli ({health.ServerId?.ToString() ?? "ID yo'q"}) — ishlatilmaydi");
                throw new ServerIdentityException(url, known, health.ServerId);
            }
        }
        else if (health.ServerId is { } learned)
        {
            KnownServerId = learned;
            if (_options.OnServerIdLearned is { } onLearned)
                await onLearned(learned);
        }
        if (health.LanPort is { } port)
            _lanPort = port;
        lock (_sync)
            _verified.Add(url);
    }

    // ---------- Fon tekshiruvi (globalda turganda lokal) ----------

    private void SetPreferred(ServerRoute route)
    {
        if (_preferred == route)
            return;
        _preferred = route;
        _options.Log?.Invoke(route == ServerRoute.Global
            ? $"Server: zaxira manzil ({GlobalUrl}) — lokal har {Api.PrimaryRecheckInterval.TotalSeconds:0} s fonda tekshiriladi"
            : $"Server: lokal manzilga qaytildi ({LocalUrl})");
        lock (_sync)
        {
            _recheckTimer?.Dispose();
            _recheckTimer = route == ServerRoute.Global && LocalUrl is not null && !_disposed
                ? _clock.CreateTimer(_ => _ = RecheckPrimaryAsync(), null, Api.PrimaryRecheckInterval, Api.PrimaryRecheckInterval)
                : null;
        }
        RouteChanged?.Invoke(route);
    }

    /// <summary>
    /// Fon: lokalga BITTA health. Tirik va ID mos → keyingi so'rovlar lokalga. Javob bermasa va lokal IP bo'lsa — LAN qidiruvi
    /// (5 daqiqada bir marta). So'rov yo'lida chaqirilmaydi (taymer).
    /// </summary>
    public async Task<bool> RecheckPrimaryAsync(CancellationToken ct = default)
    {
        if (_preferred != ServerRoute.Global || LocalUrl is null || _disposed || Interlocked.Exchange(ref _rechecking, 1) == 1)
            return false;
        try
        {
            var url = LocalUrl;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(Api.ConnectTimeout + TimeSpan.FromSeconds(2));
                var health = await AnonymousClient(url).HealthAsync(cts.Token);
                lock (_sync)
                    _verified.Remove(url);
                await AcceptIdentityAsync(url, health);
                SetPreferred(ServerRoute.Local);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ServerException
                                           or ServerIdentityException or System.Text.Json.JsonException)
            {
                return await TryDiscoverAsync(force: false, ct);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _rechecking, 0);
        }
    }

    /// <summary>
    /// B4 (3d): manzillarni qo'lda almashtirish (Sozlamalar yoki «Server yo'q»). Chaqiruvchi yangi manzilni oldindan tekshirgan
    /// (tirik, shu server ID). Server ID va kalit o'zgarmaydi. Yo'l tanlovi, tekshirilgan manzillar va fon taymeri qaytadan
    /// boshlanadi; <see cref="RouteChanged"/> — real-time hub yangi manzil bilan qayta quriladi.
    /// </summary>
    public void SetAddresses(string? localUrl, string? globalUrl)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var local = Normalize(localUrl);
        var global = Normalize(globalUrl);
        if (local is null && global is null)
            throw new ArgumentException("Kamida bitta manzil kerak.");
        ServerRoute preferred;
        lock (_sync)
        {
            LocalUrl = local;
            GlobalUrl = global;
            _verified.Clear();
            _recheckTimer?.Dispose();
            _recheckTimer = null;
            _initialChosen = false;
            _preferred = preferred = local is not null ? ServerRoute.Local : ServerRoute.Global;
        }
        Route = ServerRoute.None;
        _options.Log?.Invoke($"Server: manzil qo'lda o'zgartirildi — lokal {local ?? "yo'q"}, global {global ?? "yo'q"}");
        RouteChanged?.Invoke(preferred);
    }

    // ---------- LAN qidiruvi ----------

    private void StartDiscoveryInBackground()
    {
        if (_options.Discovery is not null && KnownServerId is not null && ServerDiscovery.IsReplaceable(LocalUrl))
            _ = Task.Run(() => TryDiscoverAsync(force: false, CancellationToken.None));
    }

    /// <summary>
    /// Lokal serverni LAN'dan izlaydi (ID bo'yicha). Topilsa: <see cref="ServerConnectionOptions.OnLocalUrlFound"/>, lokal manzil
    /// almashadi, keyingi so'rovlar lokalga. Domen/kompyuter nomi lokal — hech qachon almashtirilmaydi.
    /// </summary>
    public async Task<bool> TryDiscoverAsync(bool force = false, CancellationToken ct = default)
    {
        if (_options.Discovery is not { } discovery || KnownServerId is not { } id || !ServerDiscovery.IsReplaceable(LocalUrl) || _disposed)
            return false;
        var found = await discovery.FindAsync(id, ServerDiscovery.PortFor(_lanPort, LocalUrl), force, ct);
        if (found is null || _disposed)
            return false;
        found = ServerClient.NormalizeUrl(found);
        if (!string.Equals(found, LocalUrl, StringComparison.OrdinalIgnoreCase))
        {
            _options.Log?.Invoke($"Server: lokal manzil topildi — {found} (avval {LocalUrl ?? "yo'q"})");
            LocalUrl = found;
            if (_options.OnLocalUrlFound is { } onFound)
                await onFound(found);
        }
        lock (_sync)
            _verified.Add(found); // qidiruv ID'ni tekshirgan
        var wasLocal = _preferred == ServerRoute.Local;
        SetPreferred(ServerRoute.Local);
        if (wasLocal)
            RouteChanged?.Invoke(ServerRoute.Local); // manzil almashdi — hub qayta qurilsin
        return true;
    }

    /// <summary>Health (anonim) — Sozlamalardagi tekshiruv uchun: manzil tirikmi va qaysi server.</summary>
    public static async Task<HealthResponse> ProbeAsync(string url, Func<string, HttpClient?>? http = null, CancellationToken ct = default)
    {
        url = ServerClient.NormalizeUrl(url);
        return await new ServerClient(url, null, http?.Invoke(url)).HealthAsync(ct);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _recheckTimer?.Dispose();
            _recheckTimer = null;
        }
    }

    /// <summary>Eski bitta manzildan migratsiya: http:// va IP yoki localhost — lokal, aks holda global.</summary>
    public static bool IsLocalAddress(string url) =>
        Uri.TryCreate(ServerClient.NormalizeUrl(url), UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttp
        && (u.IsLoopback || u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6);
}
