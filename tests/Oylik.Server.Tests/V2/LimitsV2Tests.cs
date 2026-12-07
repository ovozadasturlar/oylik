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
/// B4 (2e): chegaralar commit'dan OLDIN — pul 0..<see cref="ApiV2.MaxMoney"/>, koeffitsient ≤ <see cref="ApiV2.MaxOvertimeCoefficient"/>,
/// avans sanasi oy ichida → 400 VALIDATION, hech narsa yozilmaydi; oy sahifasi keyin ham ochiladi. Hisob oshib ketsa — 400 (500 emas).
/// </summary>
public sealed class LimitsV2Tests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HttpClient _admin = null!;
    private HttpClient _bux = null!;

    public async Task InitializeAsync()
    {
        _server.Clock.Now = new DateTimeOffset(2026, 10, 14, 10, 0, 0, TimeSpan.FromHours(5));
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        (_admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        (await _admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("bux", "bux", UserRole.Buxgalter, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        (_bux, _) = await _server.LoginV2Async(apiKey, "bux", "parol-123");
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

    private static async Task<ProblemDto> BadRequestAsync(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        var problem = (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!;
        problem.Code.Should().Be(ProblemCodes.Validation);
        return problem;
    }

    private async Task<(PeriodDto Period, PayrollLineDto Line)> MonthWithLineAsync()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var employee = await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov Xodim", MonthlySalary: 6_000_000), Api.Json));
        var line = (await PageAsync(period.Id)).Lines.Single(l => l.EmployeeId == employee.Id);
        line = (await Ok<LineUpdateResponse>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(period.Id, employee.Id),
            new UpdateLineRequest(DaysWorked: 10, RowVersion: line.RowVersion), Api.Json))).Line;
        return (period, line);
    }

    private async Task<PayrollPageDto> PageAsync(Guid periodId) =>
        (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(periodId), Api.Json))!;

    [Fact]
    public void Core_days_limit_matches_the_contract() =>
        Core.Domain.PayrollMath.MaxDaysWorked.Should().Be(ApiV2.MaxDaysWorked);

    [Fact]
    public async Task Huge_daily_rate_is_400_and_the_month_still_opens()
    {
        var (period, line) = await MonthWithLineAsync();

        foreach (var request in new[]
                 {
                     new UpdateLineRequest(DailyRate: 1_000_000_000_000_000_000, RowVersion: line.RowVersion),
                     new UpdateLineRequest(MonthlySalary: ApiV2.MaxMoney + 1, RowVersion: line.RowVersion),
                     new UpdateLineRequest(DailyRate: -1, RowVersion: line.RowVersion),
                 })
            (await BadRequestAsync(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(period.Id, line.EmployeeId), request, Api.Json)))
                .Detail.Should().Be("InvalidAmount");

        var page = await PageAsync(period.Id); // 200 — sahifa buzilmadi
        page.Lines.Single().Should().Match<PayrollLineDto>(l => l.DailyRate == 200_000 && l.Total == 2_000_000 && l.RowVersion == line.RowVersion,
            "rad etilgan so'rov hech narsa yozmadi");

        // Chegaraning o'zi — ruxsat
        var max = await Ok<LineUpdateResponse>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(period.Id, line.EmployeeId),
            new UpdateLineRequest(DailyRate: ApiV2.MaxMoney, RowVersion: line.RowVersion), Api.Json));
        max.Line.Total.Should().Be(10 * ApiV2.MaxMoney);
        (await PageAsync(period.Id)).Summary.TotalSalary.Should().Be(10 * ApiV2.MaxMoney);
    }

    [Fact]
    public async Task Advance_amount_and_date_are_checked_before_saving()
    {
        var (period, line) = await MonthWithLineAsync();
        var route = ApiV2.Routes.PeriodAdvances(period.Id);

        (await BadRequestAsync(await _bux.PostAsJsonAsync(route, new CreateAdvanceRequest(line.EmployeeId, new DateOnly(2026, 10, 5), ApiV2.MaxMoney + 1), Api.Json)))
            .Detail.Should().Be("InvalidAmount");
        foreach (var outside in new[] { new DateOnly(2026, 9, 30), new DateOnly(2026, 11, 1), new DateOnly(2025, 10, 5) })
            (await BadRequestAsync(await _bux.PostAsJsonAsync(route, new CreateAdvanceRequest(line.EmployeeId, outside, 100_000), Api.Json)))
                .Title.Should().Contain("ichida");
        (await PageAsync(period.Id)).Summary.TotalAdvance.Should().Be(0);

        await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(route, new CreateAdvanceRequest(line.EmployeeId, new DateOnly(2026, 10, 31), 100_000), Api.Json));
        (await PageAsync(period.Id)).Summary.TotalAdvance.Should().Be(100_000);
    }

    [Fact]
    public async Task Employee_card_settings_and_import_respect_the_limits()
    {
        (await BadRequestAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees,
            new CreateEmployeeRequest("Test A", MonthlySalary: ApiV2.MaxMoney + 1), Api.Json))).Detail.Should().Be("InvalidAmount");
        (await BadRequestAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees,
            new CreateEmployeeRequest("Test A", DailyRate: ApiV2.MaxMoney + 1), Api.Json))).Detail.Should().Be("InvalidAmount");
        var employee = await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Test A", MonthlySalary: 3_000_000), Api.Json));
        (await BadRequestAsync(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(employee.Id),
            new UpdateEmployeeRequest(MonthlySalary: long.MaxValue, RowVersion: employee.RowVersion), Api.Json))).Detail.Should().Be("InvalidAmount");
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Should().ContainSingle()
            .Which.MonthlySalary.Should().Be(3_000_000);

        var settings = (await _admin.GetFromJsonAsync<SettingsDto>(ApiV2.Routes.Settings, Api.Json))!;
        foreach (var policy in new[]
                 {
                     settings.Policy with { OvertimeMode = OvertimeMode.Coefficient, OvertimeCoefficient = ApiV2.MaxOvertimeCoefficient + 0.5m },
                     settings.Policy with { OvertimeMode = OvertimeMode.HourlyRate, OvertimeHourlyRate = ApiV2.MaxMoney + 1 },
                 })
            await BadRequestAsync(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(Policy: policy, RowVersion: settings.RowVersion), Api.Json));
        (await Ok<SettingsDto>(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(
                Policy: settings.Policy with { OvertimeMode = OvertimeMode.Coefficient, OvertimeCoefficient = ApiV2.MaxOvertimeCoefficient },
                RowVersion: settings.RowVersion), Api.Json)))
            .Policy.OvertimeCoefficient.Should().Be(ApiV2.MaxOvertimeCoefficient);

        var res = await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Test B", ApiV2.MaxMoney + 1, 100_000, 5),
            new ImportRowDto("Test C", 3_000_000, 100_000, 5, Advance: ApiV2.MaxMoney + 1),
            new ImportRowDto("Test D", 3_000_000, 100_000, 5),
        ]), Api.Json));
        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 1 && r.LinesWritten == 1 && r.Skipped == 2);
    }

    /// <summary>
    /// Bazada (masalan eski ko'chirishdan) chegaradan katta qiymat: oy yig'indisi long'dan oshadi — jim aylanmaydi (manfiy summa),
    /// yozuv saqlashdan OLDIN 400 bilan rad etiladi, oy sahifasi keyin ham ochiladi.
    /// </summary>
    [Fact]
    public async Task Arithmetic_overflow_is_a_400_and_nothing_is_saved()
    {
        var (period, line) = await MonthWithLineAsync();
        var other = await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Test A", MonthlySalary: 3_000_000), Api.Json));
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var big = await db.Lines.SingleAsync(l => l.EmployeeId == line.EmployeeId);
            (big.DaysWorked, big.DailyRate) = (20, long.MaxValue / 20); // Jami ≈ long.MaxValue — o'zi sig'adi
            await db.SaveChangesAsync();
        }
        var before = (await PageAsync(period.Id)).Lines.Single(l => l.EmployeeId == other.Id);

        (await BadRequestAsync(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(period.Id, other.Id),
            new UpdateLineRequest(DaysWorked: 1, RowVersion: before.RowVersion), Api.Json))).Detail.Should().Be("InvalidAmount");

        var page = await PageAsync(period.Id); // 200
        page.Lines.Single(l => l.EmployeeId == other.Id).Should().Match<PayrollLineDto>(l => l.DaysWorked == 0 && l.RowVersion == before.RowVersion, "saqlanmadi");
        page.Summary.TotalSalary.Should().BePositive("yig'indi aylanib manfiy bo'lmadi");
    }
}
