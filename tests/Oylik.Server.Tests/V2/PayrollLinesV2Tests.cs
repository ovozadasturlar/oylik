using System.Globalization;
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
/// B4 (2c): oy qatorini olib tashlash — pul (Jami, avans) yoki davomat (ishlangan daqiqa) bor bo'lsa 409 LINE_NOT_EMPTY, jadvalli
/// qator ham (kun 0 bo'lsa-da); tekshiruv joriy hisob bo'yicha. POST …/lines/{employeeId} — faol xodimni ochiq oyga qaytarish.
/// </summary>
public sealed class PayrollLinesV2Tests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HttpClient _admin = null!;
    private HttpClient _bux = null!;
    private HttpClient _rahbar = null!;

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    public async Task InitializeAsync()
    {
        _server.Clock.Now = At(14, 10);
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        (_admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        var admin = _admin;
        foreach (var (login, role) in new[] { ("bux", UserRole.Buxgalter), ("rahbar", UserRole.Rahbar) })
            (await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest(login, login, role, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        (_bux, _) = await _server.LoginV2Async(apiKey, "bux", "parol-123");
        (_rahbar, _) = await _server.LoginV2Async(apiKey, "rahbar", "parol-123");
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

    private async Task<EmployeeV2Dto> CreateAsync(string name, CalcMode mode = CalcMode.Daily) =>
        await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name, CalcMode: mode, MonthlySalary: 6_000_000), Api.Json));

    private async Task<List<Guid>> LinesAsync(Guid periodId) =>
        (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(periodId), Api.Json))!.Lines.Select(l => l.EmployeeId).ToList();

    [Fact]
    public async Task Schedule_line_with_attendance_cannot_be_removed_even_when_the_stored_value_is_stale()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var schedule = (await _bux.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var employee = await CreateAsync("Sinov Xodim", CalcMode.Schedule);
        (await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(employee.Id), new AssignScheduleRequest(schedule.Id, new DateOnly(2026, 10, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        var inAt = At(12, start.Hour, start.Minute);
        foreach (var (type, at) in new[] { (AttendanceType.In, inAt), (AttendanceType.Out, inAt.AddMinutes(schedule.DurationMinutes)) })
            await Ok<EventV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(employee.Id, type, at, "qo'lda"), Api.Json));

        await ProblemAsync(await _bux.DeleteAsync(ApiV2.Routes.Line(period.Id, employee.Id)), HttpStatusCode.Conflict, ProblemCodes.LineNotEmpty);

        // Bazadagi qator eskirgan (0) — tekshiruv baribir joriy hisob bo'yicha
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var line = await db.Lines.SingleAsync(l => l.EmployeeId == employee.Id);
            (line.BasePay, line.OvertimePay, line.WorkedMinutes) = (0, 0, 0);
            await db.SaveChangesAsync();
        }
        await ProblemAsync(await _bux.DeleteAsync(ApiV2.Routes.Line(period.Id, employee.Id)), HttpStatusCode.Conflict, ProblemCodes.LineNotEmpty);
        (await LinesAsync(period.Id)).Should().Contain(employee.Id, "oylik yo'qolmadi");
    }

    [Fact]
    public async Task Empty_line_is_removed_and_an_active_employee_can_be_added_back_to_the_open_month()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var employee = await CreateAsync("Sinov Xodim");
        var other = await CreateAsync("Test A");

        (await _bux.DeleteAsync(ApiV2.Routes.Line(period.Id, employee.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent, "kun 0, avans yo'q");
        (await LinesAsync(period.Id)).Should().Equal(other.Id);

        (await _rahbar.PostAsJsonAsync(ApiV2.Routes.Line(period.Id, employee.Id), new { }, Api.Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var added = await Ok<LineUpdateResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Line(period.Id, employee.Id), new { }, Api.Json));
        added.Line.Should().Match<PayrollLineDto>(l => l.EmployeeId == employee.Id && l.MonthlySalary == 6_000_000 && l.Total == 0);
        added.Summary.Employees.Should().Be(2);
        (await LinesAsync(period.Id)).Should().BeEquivalentTo([employee.Id, other.Id]);

        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Line(period.Id, employee.Id), new { }, Api.Json), HttpStatusCode.Conflict, ProblemCodes.Validation);
        (await _bux.PostAsJsonAsync(ApiV2.Routes.Line(period.Id, Guid.NewGuid()), new { }, Api.Json)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _bux.PostAsJsonAsync(ApiV2.Routes.Line(Guid.NewGuid(), employee.Id), new { }, Api.Json)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Nofaol xodim — 400
        (await _bux.DeleteAsync(ApiV2.Routes.Line(period.Id, other.Id))).EnsureSuccessStatusCode();
        var card = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Single(e => e.Id == other.Id);
        (await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(other.Id), new UpdateEmployeeRequest(IsActive: false, RowVersion: card.RowVersion), Api.Json))
            .EnsureSuccessStatusCode();
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Line(period.Id, other.Id), new { }, Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);

        // Yopiq oy — 409 PERIOD_CLOSED (qator qo'shilmaydi)
        (await _bux.DeleteAsync(ApiV2.Routes.Line(period.Id, employee.Id))).EnsureSuccessStatusCode();
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Line(period.Id, employee.Id), new { }, Api.Json), HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);
    }
}
