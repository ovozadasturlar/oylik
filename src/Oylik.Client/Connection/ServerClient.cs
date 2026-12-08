using System.Net;
using System.Net.Http.Json;
using Oylik.Contracts;

namespace Oylik.Client.Connection;

public sealed class ServerException(HttpStatusCode status, string message, string? code = null, System.Text.Json.JsonElement? current = null,
    string? detail = null) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    /// <summary>v2 ProblemDto kodi (<c>ROW_CONFLICT</c>, <c>TERMINAL_OWNED</c>, …); v1 javoblarida null.</summary>
    public string? Code { get; } = code;

    /// <summary>409 ROW_CONFLICT: serverdagi joriy yozuv (JSON).</summary>
    public System.Text.Json.JsonElement? Current { get; } = current;

    /// <summary>ProblemDto.detail (masalan, Core DomainError nomi — klient o'z tilida matn tanlaydi).</summary>
    public string? Detail { get; } = detail;
}

/// <summary>TZ 6 endpointlari (desktop tomoni). DTO'lar faqat Oylik.Contracts dan.</summary>

public sealed class ServerClient
{
    /// <summary>6.1: ulanish o'rnatilmasa <see cref="Api.ConnectTimeout"/> da tugaydi (zaxiraga o'tish sababi); so'rov — 20 s.</summary>
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        ConnectTimeout = Api.ConnectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), // DNS/IP almashsa yangi ulanish
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string? _apiKey;

    /// <param name="http">Testlar uchun (WebApplicationFactory); null — umumiy HttpClient.</param>
    private readonly Func<string?>? _bearer;

    /// <param name="bearer">v2 foydalanuvchi sessiyasi (<c>Authorization: Bearer</c>) — har so'rovda o'qiladi; null — sessiyasiz.</param>
    public ServerClient(string baseUrl, string? apiKey, HttpClient? http = null, Func<string?>? bearer = null)
    {
        _base = new Uri(NormalizeUrl(baseUrl) + "/");
        _apiKey = apiKey;
        _http = http ?? SharedHttp;
        _bearer = bearer;
    }

    /// <summary>Oxiridagi "/" olib tashlanadi; sxema bo'lmasa http:// qo'shiladi.</summary>
    public static string NormalizeUrl(string url)
    {
        url = url.Trim().TrimEnd('/');
        if (!url.Contains("://", StringComparison.Ordinal))
            url = "http://" + url;
        return url;
    }

    public static bool IsValidUrl(string url) =>
        Uri.TryCreate(NormalizeUrl(url), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    private HttpRequestMessage Request(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, new Uri(_base, path.TrimStart('/')));
        if (_apiKey is not null)
            req.Headers.Add(Api.ApiKeyHeader, _apiKey);
        if (_bearer?.Invoke() is { Length: > 0 } token)
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            req.Content = JsonContent.Create(body, body.GetType(), options: Api.Json);
        return req;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage req, CancellationToken ct = default)
    {
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json, ct))!;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode)
            return;
        string? title = null, code = null, detail = null;
        System.Text.Json.JsonElement? current = null;
        try
        {
            var problem = await res.Content.ReadFromJsonAsync<ProblemBody>(Api.Json, ct);
            (title, code, current, detail) = (problem?.Title, problem?.Code, problem?.Current, problem?.Detail);
        }
        catch (Exception)
        {
            // matn JSON emas
        }
        throw new ServerException(res.StatusCode, title ?? $"{(int)res.StatusCode} {res.ReasonPhrase}", code,
            current is { ValueKind: not System.Text.Json.JsonValueKind.Undefined and not System.Text.Json.JsonValueKind.Null } ? current : null, detail);
    }

    private sealed record ProblemBody(string? Title, string? Code, System.Text.Json.JsonElement? Current, string? Detail);

    /// <summary>
    /// Umumiy chaqiruv (agent v2 yo'llari uchun): X-Api-Key, tana va javob — <see cref="Api.Json"/>; xato — <see cref="ServerException"/>
    /// (status, ProblemDto kodi, sarlavha). 204 / bo'sh tana — <c>default</c>.
    /// </summary>
    public async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        using var res = await _http.SendAsync(Request(method, path, body), ct);
        await EnsureSuccessAsync(res, ct);
        if (res.StatusCode == HttpStatusCode.NoContent || res.Content.Headers.ContentLength == 0)
            return default;
        return await res.Content.ReadFromJsonAsync<T>(Api.Json, ct);
    }

    /// <summary>Ikkilik javob (masalan, yuz JPEG). 404 — null.</summary>
    public async Task<byte[]?> GetBytesAsync(string path, CancellationToken ct = default)
    {
        using var res = await _http.SendAsync(Request(HttpMethod.Get, path), ct);
        if (res.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(res, ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Ikkilik tana (masalan, yuz JPEG — <paramref name="contentType"/> image/jpeg).</summary>
    public async Task SendBytesAsync(HttpMethod method, string path, byte[] content, string contentType, CancellationToken ct = default)
    {
        using var req = Request(method, path);
        req.Content = new ByteArrayContent(content);
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
    }

    /// <summary>Javobsiz (204) chaqiruv.</summary>
    public async Task SendAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        using var res = await _http.SendAsync(Request(method, path, body), ct);
        await EnsureSuccessAsync(res, ct);
    }

    public Task<HealthResponse> HealthAsync(CancellationToken ct = default) =>
        SendAsync<HealthResponse>(Request(HttpMethod.Get, Api.Routes.Health), ct);

    public Task<RegisterInstallationResponse> RegisterAsync(string name, string registrationKey, Guid installationId) =>
        SendAsync<RegisterInstallationResponse>(Request(HttpMethod.Post, Api.Routes.Installations,
            new RegisterInstallationRequest(name, registrationKey, installationId)));

    public Task<PairingCodeResponse> CreatePairingCodeAsync(Guid installationId) =>
        SendAsync<PairingCodeResponse>(Request(HttpMethod.Post, Api.Routes.PairingCodes(installationId)));

    /// <summary>Bosqich 3: ikkinchi mashina (zavod) uchun ulanish kodi (asosiy mashina, X-Api-Key).</summary>
    /// <param name="kind">B4 (1c): kod qaysi kalit turi uchun — JOIN'da tur mos bo'lishi shart.</param>
    public Task<JoinCodeResponse> CreateJoinCodeAsync(Guid installationId, ClientKind kind = ClientKind.Desktop) =>
        SendAsync<JoinCodeResponse>(Request(HttpMethod.Post, Api.Routes.JoinCodes(installationId), new CreateJoinCodeRequest(kind)));

    /// <summary>
    /// Bosqich 3: mavjud o'rnatmaga ulanish (kalitsiz) — o'z ApiKey'i va tabel diapazoni. Bosqich 5: <paramref name="kind"/> =
    /// Agent — cheklangan agent kaliti (tabel diapazoni olmaydi, TabelBase = 0). 0.3.4: kompyuter identifikatori
    /// (<see cref="Oylik.Core.MachineIdentity"/>, xeshlangan) avtomatik — server shu kompyuterning shu turdagi eski kalitini bekor qiladi.
    /// Desktop — Windows foydalanuvchisiga ham bog'langan (bitta PC'dagi ikki Windows hisobi ikki kompyuter hisoblanadi).
    /// </summary>
    public Task<JoinInstallationResponse> JoinAsync(Guid installationId, string code, string name, ClientKind kind = ClientKind.Desktop) =>
        SendAsync<JoinInstallationResponse>(Request(HttpMethod.Post, Api.Routes.JoinInstallation,
            new JoinInstallationRequest(installationId, code, name, kind, Oylik.Core.MachineIdentity.Get(perUser: kind == ClientKind.Desktop))));

    /// <summary>Bosqich 3: xodimlar pull — <paramref name="updatedSince"/> (shu jumladan) dan keyin o'zgarganlar; null — hammasi.</summary>
    public Task<List<EmployeeDto>> GetEmployeesAsync(DateTimeOffset? updatedSince)
    {
        var path = updatedSince is { } since
            ? $"{Api.Routes.Employees}?updatedSince={Uri.EscapeDataString(since.ToString("O", System.Globalization.CultureInfo.InvariantCulture))}"
            : Api.Routes.Employees;
        return SendAsync<List<EmployeeDto>>(Request(HttpMethod.Get, path));
    }

    public Task<List<DeviceDto>> GetDevicesAsync() =>
        SendAsync<List<DeviceDto>>(Request(HttpMethod.Get, Api.Routes.Devices));

    public Task<DeviceDto> DeactivateDeviceAsync(Guid id) =>
        SendAsync<DeviceDto>(Request(HttpMethod.Post, Api.Routes.DeactivateDevice(id)));

}
