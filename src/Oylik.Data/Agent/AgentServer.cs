using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Data.Sync;

namespace Oylik.Data.Agent;

/// <summary>
/// Bosqich 5: agentga kerak bo'lgan server amallari (Agent kalit bilan ruxsat etilganlar). Interfeys — testlar soxta server
/// beradi; haqiqiysi <see cref="HttpAgentServer"/> (<see cref="ServerClient"/> ustida). Xatolar: <see cref="ServerException"/>,
/// <see cref="HttpRequestException"/>, <see cref="TaskCanceledException"/> (chaqiruvchi ushlaydi).
/// </summary>
public interface IAgentServer
{
    /// <summary>GET /api/employees?updatedSince= — <paramref name="updatedSince"/> (shu jumladan) dan keyin o'zgarganlar; null — hammasi.</summary>
    Task<IReadOnlyList<EmployeeDto>> GetEmployeesAsync(DateTimeOffset? updatedSince, CancellationToken ct);

    /// <summary>PUT /api/employees — terminaldan import: faqat YANGI tabellar (server mavjudni o'zgartirmaydi, Skipped qaytaradi).</summary>
    Task<PutEmployeesResult> PutEmployeesAsync(IReadOnlyList<EmployeeDto> employees, CancellationToken ct);

    /// <summary>POST /api/attendance/events — outbox.</summary>
    Task<PostEventsResponse> PostEventsAsync(IReadOnlyList<AttendanceEventDto> events, CancellationToken ct);

    /// <summary>GET /api/v2/terminal/commands?pending=true (server olinganlarni Running qiladi — qayta bermaydi).</summary>
    Task<IReadOnlyList<TerminalCommandDto>> GetPendingCommandsAsync(CancellationToken ct);

    /// <summary>POST /api/v2/terminal/commands/{id}/result. Error null — Done.</summary>
    Task PostCommandResultAsync(Guid id, TerminalCommandResultRequest result, CancellationToken ct);

    /// <summary>PUT /api/terminal/status — javobda server bergan <see cref="TerminalStatusDto.AgentId"/>.</summary>
    Task<TerminalStatusDto> PutTerminalStatusAsync(TerminalStatusDto status, CancellationToken ct);

    /// <summary>GET /api/employees/{id}/face — null: yuz yo'q.</summary>
    Task<EmployeeFaceDto?> GetFaceAsync(Guid employeeId, CancellationToken ct);

    /// <summary>
    /// PUT /api/employees/{id}/face — tiklash: terminaldagi yuz → server. Serverda yuz bo'lsa ustiga yozilmaydi — MAVJUD yuz
    /// (eski UpdatedAt) qaytadi.
    /// </summary>
    Task<EmployeeFaceDto> PutFaceAsync(Guid employeeId, byte[] jpeg, CancellationToken ct);

    /// <summary>Real-time hub uchun: oxirgi ishlagan manzil.</summary>
    string HubBaseUrl { get; }

    // ---------- Bosqich 8 (API v2 §6): terminallar nusxasi, holat, xom tanishlar ----------

    /// <summary>PUT /api/v2/terminals — agent.json ro'yxati (faqat seriyasi ma'lumlar); boshqa agent egalik qilsa 409 TERMINAL_OWNED.</summary>
    Task<IReadOnlyList<TerminalViewDto>> PutTerminalsAsync(IReadOnlyList<TerminalConfigDto> terminals, CancellationToken ct);

    /// <summary>POST /api/v2/terminals/status — har terminal holati (DeviceId agentdan). Ro'yxatda yo'q seriya → 400 (avval PUT).</summary>
    Task PostTerminalStatusAsync(IReadOnlyList<TerminalStatusV2Dto> statuses, CancellationToken ct);

    /// <summary>POST /api/v2/terminal/taps — xom tanishlar → server qarori. Holati yuborilmagan terminal → 400 («avval status»).</summary>
    Task<PostTapsResponse> PostTapsAsync(IReadOnlyList<TapDto> taps, CancellationToken ct);
}

/// <summary>Haqiqiy server: <see cref="ServerConnection"/> (lokal → global yo'l tanlovi) + <see cref="ServerClient"/>.</summary>
public sealed class HttpAgentServer(ServerConnection connection) : IAgentServer
{
    public ServerConnection Connection => connection;

    public string HubBaseUrl => connection.HubBaseUrl;

    public async Task<IReadOnlyList<EmployeeDto>> GetEmployeesAsync(DateTimeOffset? updatedSince, CancellationToken ct) =>
        await connection.RunAsync(c => c.GetEmployeesAsync(updatedSince), ct);

    public Task<PutEmployeesResult> PutEmployeesAsync(IReadOnlyList<EmployeeDto> employees, CancellationToken ct) =>
        connection.RunAsync(c => c.PutEmployeeDtosAsync(employees, ct), ct);

    public Task<PostEventsResponse> PostEventsAsync(IReadOnlyList<AttendanceEventDto> events, CancellationToken ct) =>
        connection.RunAsync(c => c.PostEventsAsync(events.Select(d => new AttendanceEvent
        {
            Id = d.Id,
            EmployeeId = d.EmployeeId,
            Type = (AttendanceEventType)(int)d.Type,
            OccurredAt = d.OccurredAt,
            DeviceId = d.DeviceId,
        })), ct);

    // Buyruqlar — v2 yo'llari, v1 DTO turlari (api-v2.md §6)
    public async Task<IReadOnlyList<TerminalCommandDto>> GetPendingCommandsAsync(CancellationToken ct) =>
        await connection.RunAsync(async c => (IReadOnlyList<TerminalCommandDto>)(await c.SendAsync<List<TerminalCommandDto>>(HttpMethod.Get, $"{ApiV2.Routes.TerminalCommands}?pending=true", null, ct) ?? []), ct);

    public Task PostCommandResultAsync(Guid id, TerminalCommandResultRequest result, CancellationToken ct) =>
        connection.RunAsync(c => c.SendAsync<TerminalCommandDto>(HttpMethod.Post, ApiV2.Routes.TerminalCommandResult(id), result, ct), ct);

    public Task<TerminalStatusDto> PutTerminalStatusAsync(TerminalStatusDto status, CancellationToken ct) =>
        connection.RunAsync(c => c.PutTerminalStatusAsync(status, ct), ct);

    public Task<EmployeeFaceDto?> GetFaceAsync(Guid employeeId, CancellationToken ct) =>
        connection.RunAsync(c => c.GetFaceAsync(employeeId, ct), ct);

    public Task<EmployeeFaceDto> PutFaceAsync(Guid employeeId, byte[] jpeg, CancellationToken ct) =>
        connection.RunAsync(c => c.PutFaceAsync(employeeId, jpeg, ct), ct);

    // ---------- API v2 §6 (Bosqich 8) — ServerClient.SendAsync (umumiy) orqali; yo'l tanlovi (lokal → global) ServerConnection'da ----------

    public async Task<IReadOnlyList<TerminalViewDto>> PutTerminalsAsync(IReadOnlyList<TerminalConfigDto> terminals, CancellationToken ct) =>
        await connection.RunAsync(async c => (IReadOnlyList<TerminalViewDto>)(await c.SendAsync<List<TerminalViewDto>>(HttpMethod.Put, ApiV2.Routes.Terminals, terminals.ToList(), ct) ?? []), ct);

    public Task PostTerminalStatusAsync(IReadOnlyList<TerminalStatusV2Dto> statuses, CancellationToken ct) =>
        connection.RunAsync(c => c.SendAsync(HttpMethod.Post, ApiV2.Routes.TerminalStatus, statuses.ToList(), ct), ct);

    public async Task<PostTapsResponse> PostTapsAsync(IReadOnlyList<TapDto> taps, CancellationToken ct) =>
        await connection.RunAsync(async c => await c.SendAsync<PostTapsResponse>(HttpMethod.Post, ApiV2.Routes.TerminalTaps, taps.ToList(), ct)
            ?? new PostTapsResponse([], [], [], []), ct);

    /// <summary>
    /// Bosqich 5: mavjud o'rnatmaga Agent kaliti bilan ulanish (kalitsiz; kod bilan). Avval lokal, ulanish o'rnatilmasa — global.
    /// 6.1: <paramref name="knownServerId"/> berilsa boshqa ID'li manzilga kod yuborilmaydi (<see cref="ServerIdentityException"/>).
    /// </summary>
    public static async Task<JoinInstallationResponse> JoinAsAgentAsync(string? localUrl, string? globalUrl, Guid installationId, string code, string name,
        TimeProvider? clock, Func<string, HttpClient?>? http, CancellationToken ct, Guid? knownServerId = null)
    {
        using var connection = new ServerConnection(localUrl, globalUrl, null, clock, http, new ServerConnectionOptions { KnownServerId = knownServerId });
        return await connection.RunAsync(c => c.JoinAsync(installationId, code, name, ClientKind.Agent), ct);
    }
}
