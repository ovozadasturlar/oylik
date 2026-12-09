using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Data;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;
using UserRole = Oylik.Contracts.V2.UserRole;
using Oylik.Legacy;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B1.3 (docs/api-v2.md §3): oylik serverda — R1–R11, R8 zanjiri, H11 ogohlantirish, rollar, rowVersion 409, yopiq oy 409,
/// avanslar, A9, import (docs/sample.xlsx tuzilmasi) → ma'lum Jami/Avans/Qoldiq, audit va Nudge.
/// </summary>
public abstract class PayrollV2Scenarios : IAsyncLifetime
{
    private TestServer _server = null!;

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;
    private HttpClient _admin = null!;
    private HttpClient _buxgalter = null!;
    private HttpClient _rahbar = null!;
    private HttpClient _qorovul = null!;
    private Guid _installation;

    public async Task InitializeAsync()
    {
        if (CreateServer() is not { } server)
            return;
        _server = server;
        var (_, id, apiKey, password) = await _server.RegisterV2Async();
        _installation = id;
        (_admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        foreach (var (login, role) in new[] { ("bux", UserRole.Buxgalter), ("rahbar", UserRole.Rahbar), ("qorovul", UserRole.Qorovul) })
            (await _admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest(login, login, role, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        (_buxgalter, _) = await _server.LoginV2Async(apiKey, "bux", "parol-123");
        (_rahbar, _) = await _server.LoginV2Async(apiKey, "rahbar", "parol-123");
        (_qorovul, _) = await _server.LoginV2Async(apiKey, "qorovul", "parol-123");
    }

    public async Task DisposeAsync()
    {
        if (_server is null)
            return;
        _server.Dispose();
        await CleanupAsync();
    }

    private static string SamplePath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "docs", "sample.xlsx")))
            dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir ?? throw new FileNotFoundException("docs/sample.xlsx"), "docs", "sample.xlsx");
    }

    private static async Task<T> Ok<T>(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
    }

    private static async Task<ProblemDto> ProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());
        var problem = (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!;
        problem.Code.Should().Be(code);
        return problem;
    }

    private Task<PayrollPageDto> PageAsync(Guid periodId, HttpClient? client = null) =>
        (client ?? _buxgalter).GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(periodId), Api.Json)!;

    private async Task<PeriodDto> CreatePeriodAsync(int year, int month) =>
        await Ok<PeriodDto>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(year, month), Api.Json));

    private async Task<ImportResponse> ImportAsync(int year, int month, params ImportRowDto[] rows) =>
        await Ok<ImportResponse>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(year, month, rows), Api.Json));

    private async Task<LineUpdateResponse> PatchAsync(Guid periodId, PayrollLineDto line, UpdateLineRequest req) =>
        await Ok<LineUpdateResponse>(await _buxgalter.PatchAsJsonAsync(ApiV2.Routes.Line(periodId, line.EmployeeId), req with { RowVersion = line.RowVersion }, Api.Json));

    private async Task AddEventsAsync(Guid employeeId, params (AttendanceType Type, DateTimeOffset At)[] events)
    {
        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        var seq = await db.Events.Select(e => (long?)e.Seq).MaxAsync() ?? 0;
        foreach (var (type, at) in events)
            db.Events.Add(new Server.AttendanceEvent
            {
                Seq = ++seq, Id = Guid.NewGuid(), InstallationId = _installation, EmployeeId = employeeId, Type = type,
                OccurredAt = at, DeviceId = Guid.NewGuid(), ReceivedAt = at,
            });
        await db.SaveChangesAsync();
    }

    private static DateTimeOffset At(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, TimeSpan.FromHours(5));

    protected async Task Sample_workbook_import_gives_known_totals_and_edits_follow_R1_R4()
    {
        var preview = ExcelImporter.Read(SamplePath(), 30);
        var rows = preview.Rows.Select(r => new ImportRowDto(r.FullName, r.MonthlySalary, r.DailyRate, r.DaysWorked, r.Advance)).ToArray();
        var result = await ImportAsync(2026, 10, rows);
        result.Should().Match<ImportResponse>(x => x.EmployeesCreated == 57 && x.LinesWritten == 57 && x.Skipped == 0);

        var period = (await _buxgalter.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single();
        var page = await PageAsync(period.Id);
        page.Lines.Should().HaveCount(57);
        page.Summary.TotalSalary.Should().Be(preview.Rows.Sum(r => PayrollMath.Total(r.DaysWorked, r.DailyRate)));
        page.Summary.TotalAdvance.Should().Be(preview.Rows.Sum(r => r.Advance));
        period.Summary.Should().Be(page.Summary, "ochiq oy ro'yxatda — joriy xulosa");
        page.Lines.Single(l => l.FullName == "Сардор").DailyRate.Should().Be(266_667);
        page.Lines.Single(l => l.FullName == "Тимур (бух)").Should().Match<PayrollLineDto>(l => l.MonthlySalary == 0 && l.DailyRate == 250_000);

        // DataTests.Import_as_period_and_changes_survive_restart bilan bir xil: 26 kun, avans 0,5 + 1 mln → 7,8 / 1,5 / 6,3 mln
        var olim = page.Lines.Single(l => l.FullName == "Олим ака (тест)");
        var edited = await PatchAsync(period.Id, olim, new UpdateLineRequest(DaysWorked: 26));
        await Ok<AdvanceDto>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(period.Id), new CreateAdvanceRequest(olim.EmployeeId, new DateOnly(2026, 10, 5), 500_000), Api.Json));
        await Ok<AdvanceDto>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(period.Id), new CreateAdvanceRequest(olim.EmployeeId, new DateOnly(2026, 10, 15), 1_000_000, "Oy o'rtasi"), Api.Json));
        olim = (await PageAsync(period.Id)).Lines.Single(l => l.EmployeeId == olim.EmployeeId);
        olim.Should().Match<PayrollLineDto>(l => l.DaysWorked == 26 && l.Total == 7_800_000 && l.AdvanceTotal == 1_500_000 && l.Remainder == 6_300_000);
        edited.Summary.Employees.Should().Be(57);

        // R1/R9: oklad → kunlik avtomatik (÷30) va xodim kartasi; R11: kun 0,5 qadam
        var salary = await PatchAsync(period.Id, olim, new UpdateLineRequest(MonthlySalary: 8_000_000));
        salary.Line.Should().Match<PayrollLineDto>(l => l.DailyRate == 266_667 && l.Total == 6_933_342);
        await ProblemAsync(await _buxgalter.PatchAsJsonAsync(ApiV2.Routes.Line(period.Id, olim.EmployeeId),
            new UpdateLineRequest(DaysWorked: 10.3m, RowVersion: salary.Line.RowVersion), Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            (await db.Staff.SingleAsync(e => e.Id == olim.EmployeeId)).Should().Match<Employee>(e => e.MonthlySalary == 8_000_000 && e.DailyRate == 266_667);
            var audit = await db.AuditLog.Where(a => a.EmployeeId == olim.EmployeeId).ToListAsync();
            audit.Should().Contain(a => a.Field == "DaysWorked" && a.NewValue == "26" && a.UserLogin == "bux" && a.PeriodId == period.Id);
            audit.Should().Contain(a => a.Entity == "Employee" && a.Field == "MonthlySalary");
        }

        // Eski rowVersion → 409 ROW_CONFLICT + joriy qator
        var stale = await _buxgalter.PatchAsJsonAsync(ApiV2.Routes.Line(period.Id, olim.EmployeeId), new UpdateLineRequest(DaysWorked: 1, RowVersion: olim.RowVersion), Api.Json);
        var conflict = await ProblemAsync(stale, HttpStatusCode.Conflict, ProblemCodes.RowConflict);
        conflict.Current!.Value.Deserialize<LineUpdateResponse>(Api.Json)!.Line.MonthlySalary.Should().Be(8_000_000);

        // Qayta import (bor xodimlar) — qator yangilanadi, yaratish yo'q. R9.3 (0.3.5): oktabr — joriy oy (soat 12.10), shuning uchun
        // qatordagi tahrir kabi karta ham yangilanadi (avval B4 2d: «karta o'zgarmaydi»; o'tgan oy importi uchun u saqlanadi —
        // ImportMatchV2Tests.Old_month_file_does_not_change_the_employee_card_but_employees_only_does).
        var again = await ImportAsync(2026, 10, new ImportRowDto("олим ака (тест)", 9_000_000, 300_000, 20));
        again.Should().Match<ImportResponse>(x => x.EmployeesCreated == 0 && x.EmployeesUpdated == 1 && x.LinesWritten == 1);
        (await PageAsync(period.Id)).Lines.Single(l => l.EmployeeId == olim.EmployeeId).Total.Should().Be(6_000_000);
        (await _buxgalter.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Single(e => e.Id == olim.EmployeeId)
            .Should().Match<EmployeeV2Dto>(e => e.MonthlySalary == 9_000_000 && e.DailyRate == 300_000 && !e.DailyRateIsManual, "joriy oy importi — karta ham");
    }

    /// <summary>TZ 5.7 «faqat xodimlar»: yangi xodim va karta (oklad/stavka) — oy, qator, avans yozilmaydi; ochiq oy bo'lsa ham.</summary>
    protected async Task Import_employees_only_writes_cards_but_no_month_lines()
    {
        var res = await Ok<ImportResponse>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 10,
            [new("Нодир", 3_000_000, 100_000, 20, Advance: 500_000)], EmployeesOnly: true), Api.Json));
        res.Should().Match<ImportResponse>(x => x.EmployeesCreated == 1 && x.LinesWritten == 0 && x.Skipped == 0);
        (await _buxgalter.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Should().BeEmpty("oy yaratilmaydi");
        var employees = (await _buxgalter.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!;
        employees.Should().ContainSingle(e => e.FullName == "Нодир" && e.MonthlySalary == 3_000_000 && e.DailyRate == 100_000);

        var period = await CreatePeriodAsync(2026, 10);
        var before = await PageAsync(period.Id);
        res = await Ok<ImportResponse>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 10,
            [new("НОДИР", 3_600_000, 120_000, 25, Advance: 700_000), new("Гайрат", 2_000_000, 66_667, 10)], EmployeesOnly: true), Api.Json));
        res.Should().Match<ImportResponse>(x => x.EmployeesCreated == 1 && x.EmployeesUpdated == 1 && x.LinesWritten == 0);
        var after = await PageAsync(period.Id);
        after.Summary.TotalAdvance.Should().Be(before.Summary.TotalAdvance, "avans yozilmaydi");
        after.Lines.Should().NotContain(l => l.FullName == "Гайрат" && l.DaysWorked != 0, "kun yozilmaydi");
        after.Lines.Where(l => l.FullName == "Нодир").Should().OnlyContain(l => l.DaysWorked == 0 && l.AdvanceTotal == 0);
        (await _buxgalter.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!
            .Should().ContainSingle(e => e.FullName == "Нодир" && e.MonthlySalary == 3_600_000 && e.DailyRate == 120_000, "karta yangilandi, dublikat bog'landi");
    }

    protected async Task Roles_guard_payroll_endpoints()
    {
        var period = await CreatePeriodAsync(2026, 10);
        (await _rahbar.GetAsync(ApiV2.Routes.Period(period.Id))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _rahbar.GetAsync(ApiV2.Routes.Sheet(period.Id))).StatusCode.Should().Be(HttpStatusCode.OK);
        await ProblemAsync(await _rahbar.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 11), Api.Json), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await _rahbar.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 10, [new("Нодир", 1, 1, 1)]), Api.Json), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await _qorovul.GetAsync(ApiV2.Routes.Periods), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await _qorovul.GetAsync(ApiV2.Routes.Period(period.Id)), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(), Api.Json), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        (await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(), Api.Json)))
            .Period.Status.Should().Be(PeriodStatus.Closed);
        await ProblemAsync(await _buxgalter.PostAsync(ApiV2.Routes.ReopenPeriod(period.Id), null), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        (await _admin.PostAsync(ApiV2.Routes.ReopenPeriod(period.Id), null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    protected async Task R5_R7_R10_open_period_exists_closed_month_and_line_removal()
    {
        await ImportAsync(2026, 10, new ImportRowDto("Нодир", 6_000_000, 200_000, 0), new ImportRowDto("Гайрат", 6_000_000, 200_000, 3));
        var period = (await _buxgalter.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single();
        await ProblemAsync(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 11), Api.Json), HttpStatusCode.Conflict, ProblemCodes.PeriodOpenExists);
        await ProblemAsync(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 13), Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);

        var page = await PageAsync(period.Id);
        var nodir = page.Lines.Single(l => l.FullName == "Нодир");
        var gayrat = page.Lines.Single(l => l.FullName == "Гайрат");
        await ProblemAsync(await _buxgalter.DeleteAsync(ApiV2.Routes.Line(period.Id, gayrat.EmployeeId)), HttpStatusCode.Conflict, ProblemCodes.LineNotEmpty);
        (await _buxgalter.DeleteAsync(ApiV2.Routes.Line(period.Id, nodir.EmployeeId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PageAsync(period.Id)).Lines.Should().ContainSingle();

        // Yopiq oy: katak, avans, import, ko'chirish — 409 PERIOD_CLOSED
        await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(), Api.Json));
        gayrat = (await PageAsync(period.Id)).Lines.Single();
        await ProblemAsync(await _buxgalter.PatchAsJsonAsync(ApiV2.Routes.Line(period.Id, gayrat.EmployeeId), new UpdateLineRequest(DaysWorked: 5, RowVersion: gayrat.RowVersion), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);
        await ProblemAsync(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(period.Id), new CreateAdvanceRequest(gayrat.EmployeeId, new DateOnly(2026, 10, 3), 1000), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);
        await ProblemAsync(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 10, [new("Гайрат", 1, 1, 1)]), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);
        await ProblemAsync(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.CopyAttendance(period.Id), new CopyAttendanceRequest(), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);
        await ProblemAsync(await _buxgalter.DeleteAsync(ApiV2.Routes.Line(period.Id, gayrat.EmployeeId)), HttpStatusCode.Conflict, ProblemCodes.PeriodClosed);

        // R5: yopilgach yangi oy — faol xodimlar bilan
        var nov = await CreatePeriodAsync(2026, 11);
        (await PageAsync(nov.Id)).Lines.Select(l => l.FullName).Should().BeEquivalentTo(["Гайрат", "Нодир"]);
    }

    protected async Task R8_debt_carries_once_through_reopen_cycle_and_reopen_chain()
    {
        // DataTests.September_debt_carries_over_once_through_reopen_cycle bilan bir xil
        await ImportAsync(2026, 9, new ImportRowDto("Олим ака", 6_000_000, 200_000, 5));
        var sep = (await _buxgalter.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single();
        var olim = (await PageAsync(sep.Id)).Lines.Single();
        await Ok<AdvanceDto>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(sep.Id), new CreateAdvanceRequest(olim.EmployeeId, new DateOnly(2026, 9, 10), 2_200_000), Api.Json));

        var closed = await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(sep.Id), new ClosePeriodRequest(), Api.Json));
        closed.Warnings.Should().BeEmpty();
        var oct = (await PageAsync(sep.Id)).Next!;
        oct.Month.Should().Be(10);
        var octLine = (await PageAsync(oct.Id)).Lines.Single();
        octLine.Should().Match<PayrollLineDto>(l => l.DebtCarried == 1_200_000 && l.AdvanceTotal == 1_200_000 && l.Remainder == -1_200_000);
        var debt = (await _buxgalter.GetFromJsonAsync<List<AdvanceDto>>(ApiV2.Routes.PeriodAdvances(oct.Id), Api.Json))!.Single();
        debt.Should().Match<AdvanceDto>(a => a.IsDebtCarry && a.Note == "Sentyabr qarzi" && a.Date == new DateOnly(2026, 10, 1));
        await ProblemAsync(await _buxgalter.DeleteAsync(ApiV2.Routes.Advance(debt.Id)), HttpStatusCode.Conflict, ProblemCodes.Validation);

        // Oktyabrni ham yopamiz → Noyabr (qarz 1,2 mln). Sentyabrni qayta ochish — zanjir: Sen + Okt, ikkala qarz yo'qoladi.
        await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(oct.Id), new ClosePeriodRequest(), Api.Json));
        var nov = (await PageAsync(oct.Id)).Next!;
        (await PageAsync(nov.Id)).Lines.Single().DebtCarried.Should().Be(1_200_000);
        var reopened = await Ok<List<PeriodDto>>(await _admin.PostAsync(ApiV2.Routes.ReopenPeriod(sep.Id), null));
        reopened.Select(p => p.Month).Should().Equal(9, 10);
        (await PageAsync(oct.Id)).Lines.Single().DebtCarried.Should().Be(0);
        (await PageAsync(nov.Id)).Lines.Single().DebtCarried.Should().Be(0);

        // Qayta yopish — idempotent (bitta qarz)
        await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(sep.Id), new ClosePeriodRequest(), Api.Json));
        await _admin.PostAsync(ApiV2.Routes.ReopenPeriod(sep.Id), null);
        await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(sep.Id), new ClosePeriodRequest(), Api.Json));
        (await _buxgalter.GetFromJsonAsync<List<AdvanceDto>>(ApiV2.Routes.PeriodAdvances(oct.Id), Api.Json))!.Should().ContainSingle(a => a.IsDebtCarry);

        // R6.5: oldingi oy ochiq bo'lsa keyingisi yopilmaydi
        await _admin.PostAsync(ApiV2.Routes.ReopenPeriod(sep.Id), null);
        await ProblemAsync(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(oct.Id), new ClosePeriodRequest(), Api.Json), HttpStatusCode.Conflict, ProblemCodes.Validation);
    }

    protected async Task Close_warns_about_unconfirmed_events_until_forced_and_copy_attendance_fills_days()
    {
        await ImportAsync(2026, 10, new ImportRowDto("Бекзод", 6_000_000, 200_000, 0), new ImportRowDto("Жамшид", 6_000_000, 200_000, 0));
        var period = (await _buxgalter.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single();
        var lines = (await PageAsync(period.Id)).Lines;
        var bekzod = lines.Single(l => l.FullName == "Бекзод");
        var jamshid = lines.Single(l => l.FullName == "Жамшид");
        await AddEventsAsync(bekzod.EmployeeId,
            (AttendanceType.In, At(10, 5, 8)), (AttendanceType.Out, At(10, 5, 17)),
            (AttendanceType.In, At(10, 6, 8)), (AttendanceType.Out, At(10, 6, 18)));
        await AddEventsAsync(jamshid.EmployeeId, (AttendanceType.In, At(10, 7, 8))); // ketdi yo'q — tasdiqlanmagan (H11)

        var page = await PageAsync(period.Id, _rahbar);
        page.Lines.Single(l => l.EmployeeId == bekzod.EmployeeId).Should().Match<PayrollLineDto>(l => l.AttendanceDays == 2 && l.AttendanceHours == 19);
        page.Summary.ClosedWarnings.Should().Be(1);

        // A9: faqat farq qilgani; Jamshid — to'liq juftlik yo'q (0 = 0)
        var copied = await Ok<CopyAttendanceResponse>(await _buxgalter.PostAsJsonAsync(ApiV2.Routes.CopyAttendance(period.Id), new CopyAttendanceRequest(), Api.Json));
        copied.Updated.Should().Be(1);
        copied.Lines.Single().Should().Match<PayrollLineDto>(l => l.EmployeeId == bekzod.EmployeeId && l.DaysWorked == 2 && l.Total == 400_000);
        using (var scope = _server.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<ServerDb>().AuditLog.SingleAsync(a => a.Field == "DaysWorked"))
                .Comment.Should().Be("Davomatdan ko'chirildi");

        // H11: ogohlantirish — yopilmaydi; force — yopiladi
        var warned = await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(), Api.Json));
        warned.Warnings.Should().Equal("UNCONFIRMED_EVENTS:1");
        warned.Period.Status.Should().Be(PeriodStatus.Open);
        var forced = await Ok<ClosePeriodResponse>(await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(Force: true), Api.Json));
        forced.Should().Match<ClosePeriodResponse>(r => r.Period.Status == PeriodStatus.Closed && r.Warnings.Count == 0);

        // Vedomost ma'lumoti: kunlar davomatdan, kunlik summa = stavka
        var sheet = (await _rahbar.GetFromJsonAsync<PaySheetDto>(ApiV2.Routes.Sheet(period.Id), Api.Json))!;
        var row = sheet.Rows.Single(r => r.EmployeeId == bekzod.EmployeeId);
        row.Days.Select(d => (d.Date.Day, d.WorkedMinutes, d.Amount)).Should().Equal((5, 540, 200_000L), (6, 600, 200_000L));
        sheet.CompanyName.Should().Be("Korxona");
        var export = (await _rahbar.GetFromJsonAsync<ExportDto>(ApiV2.Routes.Export(period.Id), Api.Json))!;
        export.Rows.Select(r => r.FullName).Should().Equal("Бекзод", "Жамшид");
        export.Rows[0].Should().Match<ExportRowDto>(r => r.CalcMode == CalcMode.Daily && r.Total == 400_000 && r.Remainder == 400_000
                                                         && r.WorkedMinutes == 0 && r.HourlyRate == null, "kunbay: soat va soatbay stavka yo'q");
    }
}

public sealed class PayrollV2Tests : PayrollV2Scenarios
{
    protected override TestServer CreateServer() => new();

    [Fact]
    public Task Sample_workbook_import_gives_known_totals_and_edits_follow_R1_R4_() => Sample_workbook_import_gives_known_totals_and_edits_follow_R1_R4();

    [Fact]
    public Task Roles_guard_payroll_endpoints_() => Roles_guard_payroll_endpoints();

    [Fact]
    public Task Import_employees_only_writes_cards_but_no_month_lines_() => Import_employees_only_writes_cards_but_no_month_lines();

    [Fact]
    public Task R5_R7_R10_open_period_exists_closed_month_and_line_removal_() => R5_R7_R10_open_period_exists_closed_month_and_line_removal();

    [Fact]
    public Task R8_debt_carries_once_through_reopen_cycle_and_reopen_chain_() => R8_debt_carries_once_through_reopen_cycle_and_reopen_chain();

    [Fact]
    public Task Close_warns_about_unconfirmed_events_until_forced_and_copy_attendance_fills_days_() => Close_warns_about_unconfirmed_events_until_forced_and_copy_attendance_fills_days();
}

/// <summary>Xuddi shu ssenariylar haqiqiy PostgreSQL'da (xmin RowVersion, timestamptz, kompozit FK) — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class PayrollV2PostgresTests : PayrollV2Scenarios
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer() => string.IsNullOrWhiteSpace(Admin)
        ? null
        : new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString);

    protected override async Task CleanupAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    public Task Sample_workbook_import_gives_known_totals_and_edits_follow_R1_R4_() => Sample_workbook_import_gives_known_totals_and_edits_follow_R1_R4();

    [PostgresFact]
    public Task Roles_guard_payroll_endpoints_() => Roles_guard_payroll_endpoints();

    [PostgresFact]
    public Task Import_employees_only_writes_cards_but_no_month_lines_() => Import_employees_only_writes_cards_but_no_month_lines();

    [PostgresFact]
    public Task R5_R7_R10_open_period_exists_closed_month_and_line_removal_() => R5_R7_R10_open_period_exists_closed_month_and_line_removal();

    [PostgresFact]
    public Task R8_debt_carries_once_through_reopen_cycle_and_reopen_chain_() => R8_debt_carries_once_through_reopen_cycle_and_reopen_chain();

    [PostgresFact]
    public Task Close_warns_about_unconfirmed_events_until_forced_and_copy_attendance_fills_days_() => Close_warns_about_unconfirmed_events_until_forced_and_copy_attendance_fills_days();
}
