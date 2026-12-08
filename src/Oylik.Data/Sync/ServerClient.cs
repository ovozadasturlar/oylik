using System.Net;
using System.Net.Http.Json;
using Oylik.Contracts;
using Oylik.Core.Domain;

namespace Oylik.Data.Sync;

public sealed class ServerException(HttpStatusCode status, string message, string? code = null, TimeSpan? retryAfter = null) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    /// <summary>v2 ProblemDto kodi (<c>ROW_CONFLICT</c>, <c>TERMINAL_OWNED</c>, …); v1 javoblarida null.</summary>
    public string? Code { get; } = code;

    /// <summary>Javobdagi <c>Retry-After</c> (soniya yoki sana − hozir; o'tgan sana — 0); sarlavha yo'q — null.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>TZ 6 endpointlari (desktop tomoni). DTO'lar faqat Oylik.Contracts dan.</summary>
/// <summary>PUT /api/employees javobi: o'zgargan va (agent kaliti uchun) e'tiborsiz qolgan xodimlar soni.</summary>
public sealed record PutEmployeesResult(int Changed, int Skipped);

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
    public ServerClient(string baseUrl, string? apiKey, HttpClient? http = null)
    {
        _base = new Uri(NormalizeUrl(baseUrl) + "/");
        _apiKey = apiKey;
        _http = http ?? SharedHttp;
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
        string? title = null, code = null;
        try
        {
            var problem = await res.Content.ReadFromJsonAsync<ProblemBody>(Api.Json, ct);
            (title, code) = (problem?.Title, problem?.Code);
        }
        catch (Exception)
        {
            // matn JSON emas
        }
        throw new ServerException(res.StatusCode, title ?? $"{(int)res.StatusCode} {res.ReasonPhrase}", code, RetryAfterOf(res.Headers.RetryAfter));
    }

    private static TimeSpan? RetryAfterOf(System.Net.Http.Headers.RetryConditionHeaderValue? header) =>
        header?.Delta is { } delta ? (delta > TimeSpan.Zero ? delta : TimeSpan.Zero)
        : header?.Date is { } at ? (at > DateTimeOffset.UtcNow ? at - DateTimeOffset.UtcNow : TimeSpan.Zero)
        : null;

    private sealed record ProblemBody(string? Title, string? Code);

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
    /// </summary>
    public Task<JoinInstallationResponse> JoinAsync(Guid installationId, string code, string name, ClientKind kind = ClientKind.Desktop) =>
        SendAsync<JoinInstallationResponse>(Request(HttpMethod.Post, Api.Routes.JoinInstallation,
            new JoinInstallationRequest(installationId, code, name, kind, Oylik.Core.MachineIdentity.Get())));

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

    /// <param name="maxShiftMinutes">H14: xodim juftlik chegarasi (telefon «Ichkarida» uchun); null — 16 soat.</param>
    /// <param name="tombstones">Bosqich 3: o'chirilgan xodimlar — IsActive=false bilan (server upsert-only).</param>
    public async Task PutEmployeesAsync(IEnumerable<Employee> employees, Func<Employee, int?>? maxShiftMinutes = null,
        IEnumerable<EmployeeTombstone>? tombstones = null)
    {
        // O'chirilgan xodim ustun: boshqa jarayon xotirasida hali ro'yxatda bo'lsa ham IsActive=false ketadi.
        var dead = (tombstones ?? []).ToList();
        var deadIds = dead.Select(t => t.Id).ToHashSet();
        var body = employees.Where(e => !deadIds.Contains(e.Id)).Select(e => ToDto(e, maxShiftMinutes?.Invoke(e))).ToList();
        body.AddRange(dead.Select(t => new EmployeeDto(t.Id, t.FullName, null, false, t.DeletedAt, null, TabelNoText(t.TabelNo))));
        using var res = await _http.SendAsync(Request(HttpMethod.Put, Api.Routes.Employees, body));
        await EnsureSuccessAsync(res, default);
    }

    /// <summary>
    /// Bosqich 5: DTO'lar bilan PUT (agent — o'z keshidan). Agent kaliti bilan faqat YANGI tabel yaratiladi; qolganlari
    /// <see cref="PutEmployeesResult.Skipped"/>.
    /// </summary>
    public Task<PutEmployeesResult> PutEmployeeDtosAsync(IEnumerable<EmployeeDto> employees, CancellationToken ct = default) =>
        SendAsync<PutEmployeesResult>(Request(HttpMethod.Put, Api.Routes.Employees, employees.ToList()), ct);

    // ---------- Bosqich 5: terminal buyruqlari, holati, yuz rasmlari ----------

    /// <summary>Desktop: buyruq berish (Pending). CaptureFace/UploadFace/DeleteUser — <c>EmployeeId</c> bilan.</summary>
    public Task<TerminalCommandDto> CreateCommandAsync(CreateTerminalCommandRequest request, CancellationToken ct = default) =>
        SendAsync<TerminalCommandDto>(Request(HttpMethod.Post, Api.Routes.TerminalCommands, request), ct);

    /// <summary>
    /// Desktop: <paramref name="since"/> (server vaqti, shu jumladan) dan keyin holati o'zgargan buyruqlar, natija bilan; null —
    /// oxirgi 50 ta. Agent kaliti bilan — Pending buyruqlar (server ularni Running qiladi), Payload bilan; <paramref name="since"/> e'tiborsiz.
    /// </summary>
    public Task<List<TerminalCommandDto>> GetCommandsAsync(DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var path = since is { } s
            ? $"{Api.Routes.TerminalCommands}?since={Uri.EscapeDataString(s.ToString("O", System.Globalization.CultureInfo.InvariantCulture))}"
            : Api.Routes.TerminalCommands;
        return SendAsync<List<TerminalCommandDto>>(Request(HttpMethod.Get, path), ct);
    }

    /// <summary>Agent: bajarilmagan buyruqlarni olish (olinganlari Running bo'ladi).</summary>
    public Task<List<TerminalCommandDto>> GetPendingCommandsAsync(CancellationToken ct = default) =>
        SendAsync<List<TerminalCommandDto>>(Request(HttpMethod.Get, $"{Api.Routes.TerminalCommands}?pending=true"), ct);

    /// <summary>Agent: natija. <c>Error</c> null — Done; CaptureFace uchun <c>ResultBase64</c> (JPEG). Takror chaqirish zararsiz.</summary>
    public Task<TerminalCommandDto> PostCommandResultAsync(Guid id, TerminalCommandResultRequest result, CancellationToken ct = default) =>
        SendAsync<TerminalCommandDto>(Request(HttpMethod.Post, Api.Routes.TerminalCommandResult(id), result), ct);

    /// <summary>Agent: o'z terminali holati (server <c>ReportedAt</c> va <c>AgentId</c> ni qo'yadi).</summary>
    public Task<TerminalStatusDto> PutTerminalStatusAsync(TerminalStatusDto status, CancellationToken ct = default) =>
        SendAsync<TerminalStatusDto>(Request(HttpMethod.Put, Api.Routes.TerminalStatus, status), ct);

    /// <summary>Desktop: har agent (terminal) holati — ko'p-zavodda bir nechta; hech bir agent yozmagan bo'lsa — bo'sh.</summary>
    public Task<List<TerminalStatusDto>> GetTerminalStatusAsync(CancellationToken ct = default) =>
        SendAsync<List<TerminalStatusDto>>(Request(HttpMethod.Get, Api.Routes.TerminalStatus), ct);

    /// <summary>Desktop/agent: xodim yuz rasmi; yo'q bo'lsa — null.</summary>
    public Task<EmployeeFaceDto?> GetFaceAsync(Guid employeeId, CancellationToken ct = default) =>
        SendOrNullAsync<EmployeeFaceDto>(Request(HttpMethod.Get, Api.Routes.EmployeeFace(employeeId)), ct);

    /// <summary>Desktop: yuz rasmini serverga yozish (terminalga yuklash — alohida UploadFace buyrug'i).</summary>
    public Task<EmployeeFaceDto> PutFaceAsync(Guid employeeId, byte[] jpeg, CancellationToken ct = default) =>
        SendAsync<EmployeeFaceDto>(Request(HttpMethod.Put, Api.Routes.EmployeeFace(employeeId),
            new EmployeeFaceDto(employeeId, Convert.ToBase64String(jpeg), default)), ct);

    private async Task<T?> SendOrNullAsync<T>(HttpRequestMessage req, CancellationToken ct) where T : class
    {
        using var res = await _http.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(res, ct);
        return await res.Content.ReadFromJsonAsync<T>(Api.Json, ct);
    }

    public Task<PostEventsResponse> PostEventsAsync(IEnumerable<AttendanceEvent> events) =>
        SendAsync<PostEventsResponse>(Request(HttpMethod.Post, Api.Routes.Events, events.Select(ToDto).ToList()));

    public Task<ServerEventDto> VoidEventAsync(Guid id, string reason) =>
        SendAsync<ServerEventDto>(Request(HttpMethod.Post, Api.Routes.VoidEvent(id), new VoidEventRequest(reason)));

    public Task<EventsPageResponse> GetEventsAsync(long sinceSeq, int limit = Api.MaxEventsPageSize) =>
        SendAsync<EventsPageResponse>(Request(HttpMethod.Get, $"{Api.Routes.Events}?sinceSeq={sinceSeq}&limit={limit}"));

    // ---------- Xaritalash ----------

    /// <summary>Bosqich 3: TabelNo ham ko'chadi — boshqa zavod terminali xodimni shu raqam bilan taniydi.</summary>
    public static EmployeeDto ToDto(Employee e, int? maxShiftMinutes) =>
        new(e.Id, e.FullName, e.Note, e.IsActive, e.UpdatedAt, maxShiftMinutes, TabelNoText(e.TabelNo));

    /// <summary>Lokal TabelNo (int, 0 — berilmagan) → DTO matni.</summary>
    public static string? TabelNoText(int tabelNo) =>
        tabelNo > 0 ? tabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    public static RemoteEmployee FromServer(EmployeeDto d) =>
        new(d.Id, d.FullName, d.Note, d.IsActive, ParseTabelNo(d.TabelNo), d.UpdatedAt);

    /// <summary>DTO matni → lokal TabelNo; raqam bo'lmasa yoki berilmagan bo'lsa null.</summary>
    public static int? ParseTabelNo(string? text) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    public static AttendanceEventDto ToDto(AttendanceEvent e) =>
        new(e.Id, e.EmployeeId, (AttendanceType)(int)e.Type, e.OccurredAt, e.DeviceId);

    public static AttendanceEvent FromServer(ServerEventDto s) => new()
    {
        Id = s.Id,
        EmployeeId = s.EmployeeId,
        Type = (AttendanceEventType)(int)s.Type,
        OccurredAt = s.OccurredAt,
        DeviceId = s.DeviceId,
        ReceivedAt = s.ReceivedAt,
        ServerSeq = s.Seq,
        IsVoided = s.IsVoided,
        VoidedAt = s.VoidedAt,
        VoidReason = s.VoidReason,
    };

    public static Device FromServer(DeviceDto d) => new()
    {
        Id = d.Id,
        Name = d.Name,
        PairedAt = d.PairedAt,
        LastSeenAt = d.LastSeenAt,
        IsActive = d.IsActive,
    };
}
