using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Xunit;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (3a): klient kaliti bilan takror so'rov bir marta bajariladi — avans (<see cref="CreateAdvanceRequest.Id"/>), qo'lda voqea
/// (<see cref="CreateManualEventRequest.Id"/>), import (<see cref="ImportRequest.RequestId"/>). Shu kalit + shu mazmun → avvalgi natija;
/// boshqa mazmun → 409 ID_CONFLICT, hech narsa yozilmaydi. Kalitsiz (eski klient) — avvalgidek.
/// </summary>
public sealed class IdempotencyV2Tests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HttpClient _desktop = null!;
    private HttpClient _admin = null!;
    private HttpClient _bux = null!;
    private Guid _installationId;
    private string _apiKey = "";

    public async Task InitializeAsync()
    {
        _server.Clock.Now = new DateTimeOffset(2026, 10, 14, 10, 0, 0, TimeSpan.FromHours(5));
        (_desktop, _installationId, _apiKey, var password) = await _server.RegisterV2Async();
        (_admin, _) = await _server.LoginV2Async(_apiKey, "admin", password);
        (await _admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("bux", "bux", UserRole.Buxgalter, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        (_bux, _) = await _server.LoginV2Async(_apiKey, "bux", "parol-123");
    }

    public Task DisposeAsync()
    {
        _server.Dispose();
        return Task.CompletedTask;
    }

    private static async Task<T> Ok<T>(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
    }

    private static async Task ProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(code);
    }

    private async Task<EmployeeV2Dto> EmployeeAsync(string name) =>
        await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name, MonthlySalary: 6_000_000), Api.Json));

    private async Task<PayrollPageDto> PageAsync(Guid periodId) =>
        (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(periodId), Api.Json))!;

    private T Db<T>(Func<ServerDb, T> query)
    {
        using var scope = _server.Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<ServerDb>());
    }

    [Fact]
    public async Task Advance_with_the_same_id_is_saved_once_and_different_data_is_an_id_conflict()
    {
        var september = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 9), Api.Json));
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(september.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var employee = await EmployeeAsync("Sinov Xodim");
        var other = await EmployeeAsync("Test A");
        var route = ApiV2.Routes.PeriodAdvances(period.Id);
        var id = Guid.NewGuid();
        var request = new CreateAdvanceRequest(employee.Id, new DateOnly(2026, 10, 5), 300_000, " naqd ", id);

        var first = await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(route, request, Api.Json));
        first.Id.Should().Be(id, "klient kaliti — avans Id'si");
        var again = await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(route, request with { Note = "naqd" }, Api.Json)); // izoh normasi bir xil
        again.Should().BeEquivalentTo(first);
        (await PageAsync(period.Id)).Summary.TotalAdvance.Should().Be(300_000, "ikkinchisi yozilmadi");

        foreach (var different in new[]
                 {
                     request with { Amount = 400_000 },
                     request with { Date = new DateOnly(2026, 10, 6) },
                     request with { Note = "boshqa" },
                     request with { EmployeeId = other.Id },
                 })
            await ProblemAsync(await _bux.PostAsJsonAsync(route, different, Api.Json), HttpStatusCode.Conflict, ProblemCodes.IdConflict);
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(september.Id), request with { Date = new DateOnly(2026, 9, 5) }, Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.IdConflict); // boshqa oy (yopiq bo'lsa ham — kalit tekshiruvi oldin)
        (await PageAsync(period.Id)).Summary.TotalAdvance.Should().Be(300_000);
        await ProblemAsync(await _bux.PostAsJsonAsync(route, request with { Id = Guid.Empty }, Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);

        // Oy keyin yopildi — javobi yo'qolgan so'rovning takrori baribir avvalgi natijani oladi (409 PERIOD_CLOSED emas)
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        (await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(route, request, Api.Json))).Id.Should().Be(id);
        await ProblemAsync(await _bux.PostAsJsonAsync(route, request with { Id = Guid.NewGuid() }, Api.Json), HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);
    }

    [Fact]
    public async Task Advance_without_an_id_is_written_every_time()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var employee = await EmployeeAsync("Sinov Xodim");
        var request = new CreateAdvanceRequest(employee.Id, new DateOnly(2026, 10, 5), 300_000);

        var ids = new[]
        {
            (await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(period.Id), request, Api.Json))).Id,
            (await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(period.Id), request, Api.Json))).Id,
        };
        ids.Should().OnlyHaveUniqueItems("eski klient — har so'rov yangi avans");
        (await PageAsync(period.Id)).Summary.TotalAdvance.Should().Be(600_000);
    }

    [Fact]
    public async Task Manual_event_with_the_same_id_is_saved_once_and_different_data_is_an_id_conflict()
    {
        var employee = await EmployeeAsync("Sinov Xodim");
        var other = await EmployeeAsync("Test A");
        var at = new DateTimeOffset(2026, 10, 13, 9, 15, 0, TimeSpan.FromHours(5));
        var id = Guid.NewGuid();
        var request = new CreateManualEventRequest(employee.Id, AttendanceType.In, at, "kartasini unutdi", id);

        var first = await Ok<EventV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, request, Api.Json));
        first.Id.Should().Be(id);
        var again = await Ok<EventV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents,
            request with { OccurredAt = at.ToUniversalTime(), Note = " kartasini unutdi " }, Api.Json)); // o'sha lahza, izoh normasi
        again.Should().BeEquivalentTo(first);
        Db(db => db.Events.Count(e => e.EmployeeId == employee.Id)).Should().Be(1);
        Db(db => db.AuditLog.Count(a => a.EntityId == id)).Should().Be(1, "audit ham bir marta");

        foreach (var different in new[]
                 {
                     request with { OccurredAt = at.AddMinutes(1) },
                     request with { Type = AttendanceType.Out },
                     request with { EmployeeId = other.Id },
                     request with { Note = null },
                 })
            await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, different, Api.Json), HttpStatusCode.Conflict, ProblemCodes.IdConflict);
        Db(db => db.Events.Count()).Should().Be(1);
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, request with { Id = Guid.Empty }, Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);

        // Bekor qilingan — takror joriy holatini oladi, yangisi yozilmaydi
        (await _bux.PostAsJsonAsync(ApiV2.Routes.VoidEvent(id), new VoidEventRequest("xato"), Api.Json)).EnsureSuccessStatusCode();
        (await Ok<EventV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, request, Api.Json))).IsVoided.Should().BeTrue();
        Db(db => db.Events.Count()).Should().Be(1);
    }

    [Fact]
    public async Task Manual_event_id_of_a_phone_event_is_an_id_conflict()
    {
        var employee = await EmployeeAsync("Sinov Xodim");
        var (phone, deviceId) = await _server.PairAsync(_desktop, _installationId);
        var at = new DateTimeOffset(2026, 10, 13, 8, 0, 0, TimeSpan.FromHours(5));
        var phoneEvent = new AttendanceEventDto(Guid.NewGuid(), employee.Id, AttendanceType.In, at, deviceId);
        (await phone.PostAsJsonAsync(Api.Routes.Events, new[] { phoneEvent }, Api.Json)).EnsureSuccessStatusCode();

        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(employee.Id, AttendanceType.In, at, null, phoneEvent.Id), Api.Json), HttpStatusCode.Conflict, ProblemCodes.IdConflict);
        Db(db => db.Events.Count()).Should().Be(1);
    }

    [Fact]
    public async Task Import_with_the_same_request_id_returns_the_first_result_without_running_again()
    {
        var requestId = Guid.NewGuid();
        var request = new ImportRequest(2026, 10,
        [
            new ImportRowDto("Sinov Xodim", 3_000_000, 100_000, 10, Advance: 200_000),
            new ImportRowDto("Test A", 3_000_000, 100_000, 12),
        ], RequestId: requestId);

        var first = await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, request, Api.Json));
        first.Should().Match<ImportResponse>(r => r.EmployeesCreated == 2 && r.LinesWritten == 2);
        var again = await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, request, Api.Json));
        again.Should().BeEquivalentTo(first, "avvalgi javob — qayta bajarilmadi");
        var period = (await _bux.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single();
        (await PageAsync(period.Id)).Summary.Should().Match<PayrollSummaryDto>(s => s.TotalAdvance == 200_000 && s.Employees == 2, "avans bir marta");

        // O'sha kalit, boshqa mazmun — 409, hech narsa o'zgarmaydi
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, request with { Rows = [request.Rows[0] with { DaysWorked = 11 }, request.Rows[1]] }, Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.IdConflict);
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, request with { EmployeesOnly = true }, Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.IdConflict);
        (await PageAsync(period.Id)).Lines.Single(l => l.FullName == "Sinov Xodim").DaysWorked.Should().Be(10);

        // Kalitsiz (eski klient) — har safar bajariladi (kun 11 yozildi); H2: avans ikkilanmaydi — o'sha «Excel'dan» yozuvi yangilanadi
        (await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import,
            request with { RequestId = null, Rows = [request.Rows[0] with { DaysWorked = 11 }, request.Rows[1]] }, Api.Json))).LinesWritten.Should().Be(2);
        var rerun = await PageAsync(period.Id);
        rerun.Lines.Single(l => l.FullName == "Sinov Xodim").DaysWorked.Should().Be(11, "kalitsiz — qayta bajarildi");
        rerun.Summary.TotalAdvance.Should().Be(200_000, "qayta import avansni qo'shmaydi");
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, request with { RequestId = Guid.Empty }, Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);
    }

    [Fact]
    public async Task Failed_import_keeps_no_record_and_old_records_expire()
    {
        var september = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 9), Api.Json));
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(september.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var failed = new ImportRequest(2026, 9, [new ImportRowDto("Sinov Xodim", 3_000_000, 100_000, 10)], RequestId: Guid.NewGuid());
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, failed, Api.Json), HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);
        Db(db => db.ImportRequests.Count()).Should().Be(0, "import bajarilmadi — kalit yozilmadi (bitta saqlash)");

        var old = new ImportRequest(2026, 10, [new ImportRowDto("Sinov Xodim", 3_000_000, 100_000, 10)], RequestId: Guid.NewGuid());
        await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, old, Api.Json));
        Db(db => db.ImportRequests.Single()).Should().Match<ImportRequestRecord>(r => r.RequestId == old.RequestId && r.InstallationId == _installationId);

        _server.Clock.Now = _server.Clock.Now.AddDays(ImportRequestRecord.RetentionDays + 1);
        (_bux, _) = await _server.LoginV2Async(_apiKey, "bux", "parol-123"); // sessiya (12 soat) tugagan
        var fresh = old with { RequestId = Guid.NewGuid() };
        await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, fresh, Api.Json));
        Db(db => db.ImportRequests.Select(r => r.RequestId).ToList()).Should().Equal(fresh.RequestId!.Value);
    }
}
