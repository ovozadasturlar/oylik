using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Xunit;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (2d, TZ 5.7): oy importi mavjud xodim KARTASINI o'zgartirmaydi (oklad/stavka/tarmoq — faqat shu oy qatoriga); kartani
/// «faqat xodimlar» yangilaydi. Ism bo'yicha moslash: faylda takror ism va bazadagi noaniq ism (bir nechta, faoli bitta emas) o'tkaziladi.
/// </summary>
public sealed class ImportMatchV2Tests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HttpClient _bux = null!;

    public async Task InitializeAsync()
    {
        _server.Clock.Now = new DateTimeOffset(2026, 10, 14, 10, 0, 0, TimeSpan.FromHours(5));
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        (await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("bux", "bux", UserRole.Buxgalter, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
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

    private async Task<EmployeeV2Dto> CreateAsync(string name, long salary = 6_000_000) =>
        await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name, MonthlySalary: salary), Api.Json));

    private async Task<EmployeeV2Dto> CardAsync(Guid id) =>
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!.Single(e => e.Id == id);

    private async Task<ImportResponse> ImportAsync(bool employeesOnly, params ImportRowDto[] rows) =>
        await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 9, rows, EmployeesOnly: employeesOnly), Api.Json));

    private async Task<PayrollPageDto> SeptemberAsync()
    {
        var period = (await _bux.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single(p => p.Month == 9);
        return (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!;
    }

    [Fact]
    public async Task Old_month_file_does_not_change_the_employee_card_but_employees_only_does()
    {
        var employee = await CreateAsync("Sinov Xodim");
        var branch = await Ok<BranchDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Branches, new CreateBranchRequest("Ombor"), Api.Json));
        var card = await CardAsync(employee.Id);
        card.Should().Match<EmployeeV2Dto>(e => e.MonthlySalary == 6_000_000 && e.DailyRate == 200_000 && e.BranchId == null);

        // Eski (sentyabr) oy fayli — kichikroq oklad, boshqa tarmoq
        var res = await ImportAsync(false, new ImportRowDto("  SINOV XODIM ", 4_500_000, 150_000, 20, BranchName: "Ombor"));
        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 0 && r.EmployeesUpdated == 0 && r.LinesWritten == 1 && r.Skipped == 0);
        res.Warnings.Should().ContainSingle().Which.Should().Contain("Ombor").And.Contain("kartaga yozilmadi");
        (await CardAsync(employee.Id)).Should().Match<EmployeeV2Dto>(e => e.MonthlySalary == 6_000_000 && e.DailyRate == 200_000 && e.BranchId == null,
            "oy importi kartani o'zgartirmaydi");
        (await SeptemberAsync()).Lines.Single(l => l.EmployeeId == employee.Id).Should().Match<PayrollLineDto>(
            l => l.MonthlySalary == 4_500_000 && l.DailyRate == 150_000 && l.DaysWorked == 20 && l.Total == 3_000_000, "oklad/stavka — faqat shu oy qatoriga");

        // «Faqat xodimlar» — karta yangilanadi
        res = await ImportAsync(true, new ImportRowDto("Sinov Xodim", 4_500_000, 150_000, 0, BranchName: "Ombor"));
        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 0 && r.EmployeesUpdated == 1 && r.LinesWritten == 0);
        (await CardAsync(employee.Id)).Should().Match<EmployeeV2Dto>(e => e.MonthlySalary == 4_500_000 && e.DailyRate == 150_000 && e.BranchId == branch.Id);
    }

    [Fact]
    public async Task Duplicate_names_in_the_file_or_ambiguous_names_in_the_database_are_skipped()
    {
        var twinA = await CreateAsync("Test B");
        var twinB = await CreateAsync("test b");
        var active = await CreateAsync("Test C", 3_000_000);
        var inactive = await CreateAsync("Test C", 9_000_000);
        var row = await CardAsync(inactive.Id);
        (await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(inactive.Id), new UpdateEmployeeRequest(IsActive: false, RowVersion: row.RowVersion), Api.Json))
            .EnsureSuccessStatusCode();

        var res = await ImportAsync(false,
            new ImportRowDto("Test A", 3_000_000, 100_000, 10, Advance: 200_000),
            new ImportRowDto("TEST A", 3_000_000, 100_000, 15, Advance: 200_000), // faylda takror
            new ImportRowDto("Test B", 3_000_000, 100_000, 5), // bazada ikkita faol — noaniq
            new ImportRowDto("Test C", 3_000_000, 100_000, 7)); // bittasi faol — o'shanga

        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 1 && r.LinesWritten == 2 && r.Skipped == 2);
        res.Warnings.Should().HaveCount(2).And.Contain(w => w.StartsWith("2-qator") && w.Contains("takror"))
            .And.Contain(w => w.StartsWith("3-qator") && w.Contains("2 ta"));
        var page = await SeptemberAsync();
        page.Lines.Single(l => l.FullName == "Test A").Should().Match<PayrollLineDto>(l => l.DaysWorked == 10 && l.AdvanceTotal == 200_000,
            "takror qator birinchisini ustidan yozmaydi, avans ikki marta qo'shilmaydi");
        page.Lines.Should().NotContain(l => l.EmployeeId == twinA.Id || l.EmployeeId == twinB.Id);
        page.Lines.Single(l => l.FullName == "Test C").EmployeeId.Should().Be(active.Id);
        page.Lines.Should().NotContain(l => l.EmployeeId == inactive.Id);
    }
}
