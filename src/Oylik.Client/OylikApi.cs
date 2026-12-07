using System.Net;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Client;

/// <summary>Kirgan foydalanuvchi sessiyasi — faqat xotirada (diskka yozilmaydi).</summary>
public sealed record UserSession(string Token, DateTimeOffset ExpiresAt, UserDto User);

/// <summary>Server bilan aloqa holati (UI: «Server yo'q» / «yangilansin» ekranlari).</summary>
public enum ApiState
{
    Unknown,
    Online,
    Unavailable,
    ProtocolMismatch,
}

/// <summary>
/// Desktop yupqa klientining server API'si (docs/api-v2.md). Har so'rov — <c>X-Api-Key</c> (kompyuter) + <c>Bearer</c> (foydalanuvchi);
/// 6.1 ikki manzil va zaxiraga o'tish — <see cref="ServerConnection"/>. Xatolar turlarga ajratiladi (<see cref="ApiException"/> avlodlari).
/// Ekranlar shu interfeys orqali ishlaydi — testlarda haqiqiy server (in-process) bilan.
/// </summary>
public interface IOylikApi
{
    UserSession? Session { get; }
    ApiState State { get; }

    /// <summary>Sessiya tugadi (401 SESSION_EXPIRED) — kirish oynasi; joriy ekran o'z holatini saqlaydi.</summary>
    event Action? SessionExpired;

    event Action<ApiState>? StateChanged;

    /// <summary>Server «o'zgarish bor» dedi (SignalR) — ekran faqat o'z sahifasini qayta so'raydi.</summary>
    event Action<SyncNudge>? Nudged;

    event Action<RealtimeState>? RealtimeChanged;

    /// <summary>Health + protokol tekshiruvi. Mos emas — <see cref="ProtocolMismatchException"/>; javobsiz — <see cref="ServerUnavailableException"/>.</summary>
    Task<HealthResponse> CheckAsync(CancellationToken ct = default);

    Task<UserSession> LoginAsync(string login, string password, CancellationToken ct = default);
    Task LogoutAsync(CancellationToken ct = default);

    Task<T> GetAsync<T>(string path, CancellationToken ct = default);
    Task<T> PostAsync<T>(string path, object? body, CancellationToken ct = default);
    Task PostAsync(string path, object? body, CancellationToken ct = default);
    Task<T> PutAsync<T>(string path, object? body, CancellationToken ct = default);
    Task<T> PatchAsync<T>(string path, object? body, CancellationToken ct = default);
    Task DeleteAsync(string path, CancellationToken ct = default);

    /// <summary>Ikkilik javob (yuz JPEG); 404 — null.</summary>
    Task<byte[]?> GetBytesAsync(string path, CancellationToken ct = default);

    Task PutBytesAsync(string path, byte[] content, string contentType, CancellationToken ct = default);

    // ---------- B4 (3d): server manzili (soxta API'larda — sukut bo'yicha yo'q) ----------

    /// <summary>Joriy server sozlamasi (LAN qidiruvi yoki qo'lda o'zgarsa yangilanadi); null — soxta API.</summary>
    ServerSettings? Settings => null;

    /// <summary>Manzil yoki server ID o'zgardi va <c>server.json</c> ga yozildi (fon oqimidan ham kelishi mumkin).</summary>
    event Action<ServerSettings>? SettingsChanged { add { } remove { } }

    /// <summary>«Mahalliy tarmoqdan qidirish»: server ID bo'yicha (5 daqiqalik chegarasiz). Topilsa — manzil saqlanadi, true.</summary>
    Task<bool> FindServerOnLanAsync(CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Manzillarni qo'lda o'zgartirish: avval <see cref="AddressCheck"/> (bittasi tirik, SHU server ID), so'ng <c>server.json</c> va
    /// ulanish. Muammo bo'lsa hech narsa o'zgarmaydi.
    /// </summary>
    Task<AddressCheckResult> ChangeAddressesAsync(string? localUrl, string? globalUrl, CancellationToken ct = default) =>
        Task.FromResult(new AddressCheckResult(AddressProblem.Unreachable));
}

public sealed class OylikApi : IOylikApi, IAsyncDisposable
{
    private readonly ServerConnection _connection;
    private readonly RealtimeChannel _realtime;
    private readonly Func<string, HttpClient?>? _http;
    private readonly Action<ServerSettings>? _saveSettings;
    private readonly Action<string>? _log;
    private readonly object _settingsLock = new();
    private UserSession? _session;
    private ApiState _state;

    /// <param name="http">Testlar uchun: manzil → HttpClient (in-process server); null — oddiy tarmoq.</param>
    /// <param name="hubHandler">Testlar uchun: SignalR handler (TestServer).</param>
    /// <param name="hubTransports">Testlar uchun: masalan faqat LongPolling.</param>
    /// <param name="discovery">B4 (3d): LAN qidiruvi (lokal IP javob bermasa, server ID bo'yicha); null — qidirilmaydi.</param>
    /// <param name="saveSettings">B4 (3d): o'zgargan sozlamani saqlash (<c>server.json</c>); null — faqat xotirada (snapshot, testlar).</param>
    public OylikApi(ServerSettings settings, TimeProvider? clock = null, Func<string, HttpClient?>? http = null,
        Func<string, HttpMessageHandler?>? hubHandler = null, HttpTransportType? hubTransports = null, Action<string>? log = null,
        ServerDiscovery? discovery = null, Action<ServerSettings>? saveSettings = null)
    {
        Settings = settings;
        _http = http;
        _saveSettings = saveSettings;
        _log = log;
        _connection = new ServerConnection(settings.LocalUrl, settings.GlobalUrl, settings.ApiKey, clock, http,
            new ServerConnectionOptions
            {
                KnownServerId = settings.ServerId,
                Bearer = () => _session?.Token,
                Log = log,
                // B4 (3d): DHCP server IP'sini almashtirsa — LAN'dan server ID bo'yicha topiladi va eslab qolinadi
                Discovery = discovery,
                OnLocalUrlFound = url => UpdateSettings(s => s with { LocalUrl = url }),
                OnServerIdLearned = id => UpdateSettings(s => s with { ServerId = id }),
            });
        // Yo'l yoki manzil almashdi (zaxira, LAN qidiruvi, qo'lda) — real-time hub tirik manzil bilan qayta quriladi
        _connection.RouteChanged += route =>
        {
            if (_session is not null)
                _ = StartRealtimeAsync(CancellationToken.None);
        };
        _realtime = new RealtimeChannel(hubHandler, hubTransports, log);
        _realtime.Nudged += n => Nudged?.Invoke(n);
        _realtime.StateChanged += (_, state) => RealtimeChanged?.Invoke(state);
    }

    public ServerSettings Settings { get; private set; }

    public event Action<ServerSettings>? SettingsChanged;

    private Task UpdateSettings(Func<ServerSettings, ServerSettings> change)
    {
        ServerSettings updated;
        lock (_settingsLock)
        {
            updated = change(Settings);
            if (updated == Settings)
                return Task.CompletedTask;
            Settings = updated;
            try
            {
                _saveSettings?.Invoke(updated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"server.json yozilmadi: {ex.Message}"); // ulanish xotirada ishlayveradi
            }
        }
        SettingsChanged?.Invoke(updated);
        return Task.CompletedTask;
    }

    public Task<bool> FindServerOnLanAsync(CancellationToken ct = default) => _connection.TryDiscoverAsync(force: true, ct);

    public async Task<AddressCheckResult> ChangeAddressesAsync(string? localUrl, string? globalUrl, CancellationToken ct = default)
    {
        var check = await AddressCheck.VerifyAsync(localUrl, globalUrl, _connection.KnownServerId ?? Settings.ServerId, _http, ct);
        if (!check.Ok)
            return check;
        _connection.SetAddresses(check.Local, check.Global);
        await UpdateSettings(s => s with { LocalUrl = check.Local, GlobalUrl = check.Global, ServerId = s.ServerId ?? check.ServerId });
        return check;
    }
    public UserSession? Session => _session;
    public ApiState State => _state;
    public RealtimeState RealtimeState => _realtime.State;

    public event Action? SessionExpired;
    public event Action<ApiState>? StateChanged;
    public event Action<SyncNudge>? Nudged;

    /// <summary>Realtime holati (Connected — qayta ulandi: ochiq sahifa to'liq qayta o'qilsin, uzilish paytidagi o'zgarishlar uchun).</summary>
    public event Action<RealtimeState>? RealtimeChanged;

    public async Task<HealthResponse> CheckAsync(CancellationToken ct = default)
    {
        var health = await RunAsync(c => c.HealthAsync(ct), ct);
        if ((health.Protocol ?? 1) != ApiV2.Protocol)
        {
            SetState(ApiState.ProtocolMismatch);
            throw new ProtocolMismatchException(health.Protocol);
        }
        return health;
    }

    public async Task<UserSession> LoginAsync(string login, string password, CancellationToken ct = default)
    {
        await CheckAsync(ct);
        var response = await RunAsync(c => c.SendAsync<LoginResponse>(HttpMethod.Post, ApiV2.Routes.Login,
            new LoginRequest(login.Trim(), password, Settings.DeviceName ?? Environment.MachineName), ct), ct);
        _session = new UserSession(response!.Token, response.ExpiresAt, response.User);
        _ = StartRealtimeAsync(CancellationToken.None); // fonda — kirish hub ulanishini kutmaydi (xatolar ichida ushlanadi)
        return _session;
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (_session is null)
            return;
        try
        {
            await PostAsync(ApiV2.Routes.Logout, null, ct);
        }
        catch (ApiException)
        {
            // server yo'q yoki sessiya allaqachon tugagan — lokal sessiya baribir unutiladi
        }
        finally
        {
            _session = null;
            await _realtime.EnsureAsync(null, null, enabled: false, ct);
        }
    }

    /// <summary>Realtime (SignalR): o'rnatma kaliti bilan; manzil — joriy yo'l (lokal/global).</summary>
    private Task StartRealtimeAsync(CancellationToken ct) =>
        _realtime.EnsureAsync(_connection.HubBaseUrl, _connection.ApiKey, enabled: true, ct);

    public async Task<T> GetAsync<T>(string path, CancellationToken ct = default) =>
        (await RunAsync(c => c.SendAsync<T>(HttpMethod.Get, path, null, ct), ct))!;

    public async Task<T> PostAsync<T>(string path, object? body, CancellationToken ct = default) =>
        (await RunAsync(c => c.SendAsync<T>(HttpMethod.Post, path, body, ct), ct))!;

    public Task PostAsync(string path, object? body, CancellationToken ct = default) =>
        RunAsync(async c => { await c.SendAsync(HttpMethod.Post, path, body, ct); return true; }, ct);

    public async Task<T> PutAsync<T>(string path, object? body, CancellationToken ct = default) =>
        (await RunAsync(c => c.SendAsync<T>(HttpMethod.Put, path, body, ct), ct))!;

    public async Task<T> PatchAsync<T>(string path, object? body, CancellationToken ct = default) =>
        (await RunAsync(c => c.SendAsync<T>(HttpMethod.Patch, path, body, ct), ct))!;

    public Task DeleteAsync(string path, CancellationToken ct = default) =>
        RunAsync(async c => { await c.SendAsync(HttpMethod.Delete, path, null, ct); return true; }, ct);

    public Task<byte[]?> GetBytesAsync(string path, CancellationToken ct = default) =>
        RunAsync(c => c.GetBytesAsync(path, ct), ct);

    public Task PutBytesAsync(string path, byte[] content, string contentType, CancellationToken ct = default) =>
        RunAsync(async c => { await c.SendBytesAsync(HttpMethod.Put, path, content, contentType, ct); return true; }, ct);

    // ---------- B2.8: o'rnatma kaliti bilan v1 endpointlar (Sozlamalar, faqat Admin ko'radi) ----------

    /// <summary>Agent yoki ikkinchi kompyuter uchun bir martalik JOIN kodi (POST /api/installations/{id}/join-codes).</summary>
    /// <param name="kind">B4 (1c): agent uchun yoki kompyuter uchun — server kodga yozadi.</param>
    public Task<JoinCodeResponse> CreateJoinCodeAsync(ClientKind kind, CancellationToken ct = default) =>
        RunAsync(c => c.CreateJoinCodeAsync(Settings.InstallationId, kind), ct);

    /// <summary>Telefon bog'lash kodi (QR ichida).</summary>
    public Task<PairingCodeResponse> CreatePairingCodeAsync(CancellationToken ct = default) =>
        RunAsync(c => c.CreatePairingCodeAsync(Settings.InstallationId), ct);

    public Task<List<DeviceDto>> GetDevicesAsync(CancellationToken ct = default) => RunAsync(c => c.GetDevicesAsync(), ct);

    public Task<DeviceDto> DeactivateDeviceAsync(Guid id, CancellationToken ct = default) => RunAsync(c => c.DeactivateDeviceAsync(id), ct);

    /// <summary>Hamma so'rov shu yerdan: zaxira manzil (ServerConnection), xato turlari, holat va sessiya hodisalari.</summary>
    private async Task<T> RunAsync<T>(Func<ServerClient, Task<T>> action, CancellationToken ct)
    {
        T result;
        try
        {
            result = await _connection.RunAsync(action, ct);
        }
        catch (ServerException ex)
        {
            throw Map(ex);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            SetState(ApiState.Unavailable);
            throw new ServerUnavailableException(ex.Message, ex);
        }
        if (_state is not ApiState.Online and not ApiState.ProtocolMismatch)
            SetState(ApiState.Online);
        if (_session is not null && _realtime.State is RealtimeState.Disconnected)
            _ = StartRealtimeAsync(CancellationToken.None); // server qaytdi — hub'ni turtish (xato ichida ushlanadi)
        return result;
    }

    private static bool IsUnavailable(Exception ex, CancellationToken ct) =>
        ServerConnection.IsConnectFailure(ex, ct) || ex is ServerIdentityException or HttpRequestException
        || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    private ApiException Map(ServerException ex)
    {
        // B4 (4b-B): 503 MAINTENANCE — server tirik (o'qish ishlaydi), faqat yozuv rad etilgan: «Server yo'q» emas, oddiy xato (matn — klientda)
        if (ex.Status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            && ex.Code != ProblemCodes.Maintenance)
        {
            SetState(ApiState.Unavailable);
            return new ServerUnavailableException(ex.Message, ex);
        }
        if (_state is not ApiState.Online and not ApiState.ProtocolMismatch)
            SetState(ApiState.Online); // javob keldi — server tirik
        switch (ex.Code)
        {
            case ProblemCodes.RowConflict:
                return new ConflictException(ex.Message, ex.Current, ex);
            case ProblemCodes.PeriodClosed:
                return new PeriodClosedException(ex.Message, ex);
            case ProblemCodes.NoPermission:
                return new NoPermissionException(ex.Message, ex);
            case ProblemCodes.InvalidCredentials when ex.Status == HttpStatusCode.Unauthorized:
                return new InvalidCredentialsException(ex.Message, ex);
            case ProblemCodes.ProtocolMismatch:
                SetState(ApiState.ProtocolMismatch);
                return new ProtocolMismatchException(null);
            case ProblemCodes.SessionExpired:
                // Hodisa bir marta (sessiya bor edi); parallel so'rovlar ham SessionExpiredException oladi
                if (_session is not null)
                {
                    _session = null;
                    SessionExpired?.Invoke();
                }
                return new SessionExpiredException(ex.Message, ex);
            default:
                return new ApiException(ex.Status, ex.Code, ex.Message, ex);
        }
    }

    private void SetState(ApiState state)
    {
        if (_state == state)
            return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    public async ValueTask DisposeAsync()
    {
        await _realtime.DisposeAsync();
        _connection.Dispose();
    }
}
