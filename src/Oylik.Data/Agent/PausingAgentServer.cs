using System.Net;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Data.Sync;

namespace Oylik.Data.Agent;

/// <summary>
/// B4 G5: server texnik rejimda (503 + <c>Retry-After</c>) — serverga keyingi urinish sarlavhadagi vaqtgacha, ko'pi bilan
/// <see cref="MaxPause"/> suriladi. Pauza davomida har chaqiruv tarmoqsiz darhol 503 <see cref="ServerException"/> bilan tugaydi —
/// sikl uni oflayn kabi ushlaydi: tanishlar outbox'da, terminal o'qish davom etadi. Sarlavha yo'q yoki 0 — pauza yo'q (keyingi tick).
/// Server/kalit almashsa sikl yangi o'rovchi yaratadi — pauza eski serverda qoladi.
/// </summary>
internal sealed class PausingAgentServer(IAgentServer inner, TimeProvider clock, Action<string> log) : IAgentServer
{
    /// <summary>Retry-After yuqori chegarasi: texnik rejim 30–60 daqiqa bo'lishi mumkin, lekin server erta qaytsa agent kutib qolmasin.</summary>
    public static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    public string HubBaseUrl => inner.HubBaseUrl;

    public Task<IReadOnlyList<EmployeeDto>> GetEmployeesAsync(DateTimeOffset? updatedSince, CancellationToken ct) => Call(() => inner.GetEmployeesAsync(updatedSince, ct));

    public Task<PutEmployeesResult> PutEmployeesAsync(IReadOnlyList<EmployeeDto> employees, CancellationToken ct) => Call(() => inner.PutEmployeesAsync(employees, ct));

    public Task<PostEventsResponse> PostEventsAsync(IReadOnlyList<AttendanceEventDto> events, CancellationToken ct) => Call(() => inner.PostEventsAsync(events, ct));

    public Task<IReadOnlyList<TerminalCommandDto>> GetPendingCommandsAsync(CancellationToken ct) => Call(() => inner.GetPendingCommandsAsync(ct));

    public Task PostCommandResultAsync(Guid id, TerminalCommandResultRequest result, CancellationToken ct) =>
        Call(async () => { await inner.PostCommandResultAsync(id, result, ct); return true; });

    public Task<TerminalStatusDto> PutTerminalStatusAsync(TerminalStatusDto status, CancellationToken ct) => Call(() => inner.PutTerminalStatusAsync(status, ct));

    public Task<EmployeeFaceDto?> GetFaceAsync(Guid employeeId, CancellationToken ct) => Call(() => inner.GetFaceAsync(employeeId, ct));

    public Task<EmployeeFaceDto> PutFaceAsync(Guid employeeId, byte[] jpeg, CancellationToken ct) => Call(() => inner.PutFaceAsync(employeeId, jpeg, ct));

    public Task<IReadOnlyList<TerminalViewDto>> PutTerminalsAsync(IReadOnlyList<TerminalConfigDto> terminals, CancellationToken ct) => Call(() => inner.PutTerminalsAsync(terminals, ct));

    public Task PostTerminalStatusAsync(IReadOnlyList<TerminalStatusV2Dto> statuses, CancellationToken ct) =>
        Call(async () => { await inner.PostTerminalStatusAsync(statuses, ct); return true; });

    public Task<PostTapsResponse> PostTapsAsync(IReadOnlyList<TapDto> taps, CancellationToken ct) => Call(() => inner.PostTapsAsync(taps, ct));

    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        DateTimeOffset until;
        lock (_gate)
            until = _pausedUntil;
        if (clock.GetUtcNow() < until)
            throw new ServerException(HttpStatusCode.ServiceUnavailable,
                $"Server texnik rejimda — keyingi urinish {until.ToLocalTime():HH:mm:ss} da", ProblemCodes.Maintenance);
        try
        {
            return await call();
        }
        catch (ServerException ex) when (ex.Status == HttpStatusCode.ServiceUnavailable && ex.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
        {
            Pause(retryAfter);
            throw;
        }
    }

    private void Pause(TimeSpan retryAfter)
    {
        var now = clock.GetUtcNow();
        var wait = retryAfter < MaxPause ? retryAfter : MaxPause;
        bool started;
        lock (_gate)
        {
            started = now >= _pausedUntil; // parallel terminallar bir tick'da bir necha 503 olishi mumkin — log bir marta
            if (now + wait > _pausedUntil)
                _pausedUntil = now + wait;
        }
        if (started)
            log($"Server texnik rejimda (503): serverga keyingi urinish {wait.TotalSeconds:0} s dan keyin (Retry-After {retryAfter.TotalSeconds:0} s"
                + (retryAfter > MaxPause ? $", {MaxPause.TotalMinutes:0} daqiqaga qisildi)" : ")") + "; tanishlar outbox'da");
    }
}
