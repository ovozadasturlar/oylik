using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B1.4 (docs/api-v2.md §4–5): xodimlar (tabel, ochiq oy, tarix, rowVersion), Staff ↔ v1 snapshot (telefon/agent/eski desktop),
/// jadvallar va biriktirish (H10, H14), kun istisnolari, sozlamalar, davomat (A1–A11, H12), audit sahifalash, yuz.
/// </summary>
public sealed class EmployeesAttendanceV2Tests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HttpClient _admin = null!;
    private HttpClient _bux = null!;
    private HttpClient _rahbar = null!;
    private HttpClient _qorovul = null!;
    private HttpClient _desktopKey = null!;
    private Guid _installation;
    private string _apiKey = "";

    // FakeClock: 2026-10-12 (dushanba) 08:00 +05
    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    public async Task InitializeAsync()
    {
        var (desktop, id, apiKey, password) = await _server.RegisterV2Async();
        _desktopKey = desktop;
        _installation = id;
        _apiKey = apiKey;
        (_admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        foreach (var (login, role) in new[] { ("bux", UserRole.Buxgalter), ("rahbar", UserRole.Rahbar), ("qorovul", UserRole.Qorovul) })
            (await _admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest(login, login, role, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        (_bux, _) = await _server.LoginV2Async(apiKey, "bux", "parol-123");
        (_rahbar, _) = await _server.LoginV2Async(apiKey, "rahbar", "parol-123");
        (_qorovul, _) = await _server.LoginV2Async(apiKey, "qorovul", "parol-123");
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

    private static async Task<ProblemDto> ProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());
        var problem = (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!;
        problem.Code.Should().Be(code);
        return problem;
    }

    private async Task<EmployeeV2Dto> CreateAsync(string name, CalcMode mode = CalcMode.Daily, long salary = 6_000_000, string? tabel = null) =>
        await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name, CalcMode: mode, MonthlySalary: salary, TabelNo: tabel), Api.Json));

    private async Task<List<EmployeeDto>> PhoneEmployeesAsync()
    {
        var (phone, _) = await _server.PairAsync(_desktopKey, _installation);
        return (await phone.GetFromJsonAsync<List<EmployeeDto>>(Api.Routes.Employees, Api.Json))!;
    }

    private async Task<EventV2Dto> ManualAsync(Guid employeeId, AttendanceType type, DateTimeOffset at, string? note = "qo'lda") =>
        await Ok<EventV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(employeeId, type, at, note), Api.Json));

    /// <summary>
    /// R1/R9: qo'lda kunlik belgisi ikkala DTO'da; xodim PATCH DailyRate=0 — karta va ochiq oy qatori avtoga, yopiq oy o'zgarmaydi.
    /// 0.3.5 (R9): joriy oy (oktabr; soat 12.10) qatoridagi kunlik kartaga o'tadi — avval sentyabr qatori edi (endi o'tgan oy, faqat qator).
    /// </summary>
    [Fact]
    public async Task Manual_daily_rate_flag_and_reset_to_auto()
    {
        var oct = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var nodir = await CreateAsync("Нодир", salary: 6_000_000);
        nodir.DailyRateIsManual.Should().BeFalse();
        var line = (await Ok<PayrollPageDto>(await _bux.GetAsync(ApiV2.Routes.Period(oct.Id)))).Lines.Single();
        var manual = await Ok<LineUpdateResponse>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(oct.Id, nodir.Id),
            new UpdateLineRequest(DailyRate: 250_000, DaysWorked: 10, RowVersion: line.RowVersion), Api.Json));
        manual.Line.DailyRateIsManual.Should().BeTrue();
        var card = (await Ok<List<EmployeeV2Dto>>(await _bux.GetAsync(ApiV2.Routes.Employees))).Single();
        (card.DailyRate, card.DailyRateIsManual).Should().Be((250_000L, true));

        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(oct.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var nov = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 11), Api.Json));
        (await Ok<PayrollPageDto>(await _bux.GetAsync(ApiV2.Routes.Period(nov.Id)))).Lines.Single()
            .Should().Match<PayrollLineDto>(l => l.DailyRate == 250_000 && l.DailyRateIsManual);
        (await Ok<PayrollPageDto>(await _bux.GetAsync(ApiV2.Routes.Period(oct.Id)))).Lines.Single().DailyRateIsManual
            .Should().BeFalse("yopiq oy qatori — nusxa, belgi ko'rsatilmaydi");

        card = (await Ok<List<EmployeeV2Dto>>(await _bux.GetAsync(ApiV2.Routes.Employees))).Single();
        var reset = await Ok<EmployeeV2Dto>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id),
            new UpdateEmployeeRequest(DailyRate: 0, RowVersion: card.RowVersion), Api.Json));
        (reset.DailyRate, reset.DailyRateIsManual).Should().Be((200_000L, false), "6 000 000 ÷ 30");
        (await Ok<PayrollPageDto>(await _bux.GetAsync(ApiV2.Routes.Period(nov.Id)))).Lines.Single()
            .Should().Match<PayrollLineDto>(l => l.DailyRate == 200_000 && !l.DailyRateIsManual, "keyingi ochiq oy qatori ham avtoga");
        (await Ok<PayrollPageDto>(await _bux.GetAsync(ApiV2.Routes.Period(oct.Id)))).Lines.Single().DailyRate
            .Should().Be(250_000, "yopiq oy o'zgarmaydi");
    }

    [Fact]
    public async Task Employees_get_tabels_join_open_period_and_reach_phones()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var nodir = await CreateAsync("Нодир");
        var gayrat = await CreateAsync("Гайрат");
        nodir.TabelNo.Should().Be("1");
        gayrat.TabelNo.Should().Be("2");
        nodir.DailyRate.Should().Be(200_000);
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Бекзод", TabelNo: "2"), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.Validation);
        await ProblemAsync(await _rahbar.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Бекзод"), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await _qorovul.GetAsync(ApiV2.Routes.Employees), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);

        // Yangi xodim ochiq oyga ham (kun 0 dan)
        var page = await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json);
        page!.Lines.Select(l => l.FullName).Should().BeEquivalentTo(["Нодир", "Гайрат"]);

        // Telefon (v1) ko'radi; ism o'zgarsa — telefonga ham
        (await PhoneEmployeesAsync()).Select(e => (e.FullName, e.TabelNo)).Should().BeEquivalentTo([("Нодир", "1"), ("Гайрат", "2")]);
        var renamed = await Ok<EmployeeV2Dto>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id), new UpdateEmployeeRequest(FullName: "Нодир ака", RowVersion: nodir.RowVersion), Api.Json));
        await ProblemAsync(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id), new UpdateEmployeeRequest(Note: "x", RowVersion: nodir.RowVersion), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.RowConflict);
        (await PhoneEmployeesAsync()).Should().Contain(e => e.Id == nodir.Id && e.FullName == "Нодир ака");

        // Tarixsiz — o'chiriladi (telefonda nofaol iz); tarixli — 409, faqat nofaol
        (await _bux.DeleteAsync(ApiV2.Routes.Employee(gayrat.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PhoneEmployeesAsync()).Should().Contain(e => e.Id == gayrat.Id && !e.IsActive);
        (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!.Lines.Should().ContainSingle();
        await ManualAsync(nodir.Id, AttendanceType.In, At(12, 8));
        var withHistory = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Single();
        withHistory.HasHistory.Should().BeTrue();
        await ProblemAsync(await _bux.DeleteAsync(ApiV2.Routes.Employee(nodir.Id)), HttpStatusCode.Conflict, ProblemCodes.EmployeeHasHistory);
        var inactive = await Ok<EmployeeV2Dto>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id), new UpdateEmployeeRequest(IsActive: false, RowVersion: withHistory.RowVersion), Api.Json));
        inactive.IsActive.Should().BeFalse();
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Should().BeEmpty();
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!.Should().ContainSingle();
        renamed.FullName.Should().Be("Нодир ака");
    }

    /// <summary>
    /// 0.3.4 (E3): avtomatik tabel kompyuterdan (sayt diapazonidan) mustaqil — asosiy (sayt 0) va JOIN qilingan (sayt 1) desktop ketma-ket
    /// 5, 6 beradi (1000001 emas); 1..999 999 dan tashqaridagi raqam hisobga olinmaydi; oraliq tugasa — validatsiya xatosi.
    /// </summary>
    [Fact]
    public async Task Auto_tabel_is_one_sequence_for_every_computer()
    {
        for (var i = 1; i <= 4; i++)
            (await CreateAsync($"Sinov {i}")).TabelNo.Should().Be(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var code = await Ok<JoinCodeResponse>(await _admin.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(ClientKind.Desktop), Api.Json));
        var join = await Ok<JoinInstallationResponse>(await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(_installation, code.Code, "Kassa-PC"), Api.Json));
        join.TabelBase.Should().Be(1_000_001, "v1 javobi o'zgarmagan — sayt 1");
        var (secondBux, _) = await _server.LoginV2Async(join.ApiKey, "bux", "parol-123");

        (await Ok<EmployeeV2Dto>(await secondBux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov 5"), Api.Json)))
            .TabelNo.Should().Be("5", "1000001 emas — ikkinchi kompyuter ham umumiy ketma-ketlikdan");
        (await CreateAsync("Sinov 6")).TabelNo.Should().Be("6");
        (await CreateAsync("Sinov 7", tabel: "1000001")).TabelNo.Should().Be("1000001", "qo'lda berilgan raqam yo'li o'zgarmagan");
        (await Ok<EmployeeV2Dto>(await secondBux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov 8"), Api.Json)))
            .TabelNo.Should().Be("7", "oraliqdan tashqaridagi raqam hisobga olinmaydi");

        (await CreateAsync("Sinov 9", tabel: "999999")).TabelNo.Should().Be("999999");
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov 10"), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.Validation);
        (await CreateAsync("Sinov 10", tabel: "8")).TabelNo.Should().Be("8", "qo'lda — bo'sh raqam");
    }

    /// <summary>
    /// 0.3.4 (E4): Xodimlar'dan kiritilgan oklad (va qo'lda kunlik) — karta va ochiq oy qatori (R9 qatordagi tahrir kabi: kunlik ÷30
    /// avtomatik, Jami qayta, audit «Oylik qatori · Oklad»); yopiq oy qatori o'zgarmaydi; qatordagi tahrir kartaga — avvalgidek.
    /// </summary>
    [Fact]
    public async Task Salary_from_the_employee_card_reaches_open_period_lines_but_not_closed_ones()
    {
        var sep = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 9), Api.Json));
        var nodir = await CreateAsync("Нодир", salary: 0);
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(sep.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var oct = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        async Task<PayrollLineDto> LineAsync(PeriodDto p) => (await Ok<PayrollPageDto>(await _bux.GetAsync(ApiV2.Routes.Period(p.Id)))).Lines.Single();
        async Task<EmployeeV2Dto> PatchAsync(UpdateEmployeeRequest req)
        {
            var card = (await Ok<List<EmployeeV2Dto>>(await _bux.GetAsync(ApiV2.Routes.Employees))).Single();
            return await Ok<EmployeeV2Dto>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id), req with { RowVersion = card.RowVersion }, Api.Json));
        }
        var line = await LineAsync(oct);
        line.MonthlySalary.Should().Be(0, "xodim oklad 0 bilan yaratilgan");
        await Ok<LineUpdateResponse>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(oct.Id, nodir.Id), new UpdateLineRequest(DaysWorked: 20, RowVersion: line.RowVersion), Api.Json));

        (await PatchAsync(new UpdateEmployeeRequest(MonthlySalary: 5_000_000))).Should()
            .Match<EmployeeV2Dto>(e => e.MonthlySalary == 5_000_000 && e.DailyRate == 166_667);
        (await LineAsync(oct)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 5_000_000 && l.DailyRate == 166_667 && !l.DailyRateIsManual
                                                                   && l.Total == 20 * 166_667, "ochiq oy qatori ham (R9 kabi)");
        (await LineAsync(sep)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 0 && l.DailyRate == 0, "yopiq oy o'zgarmaydi");
        var audit = (await _bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?employeeId={nodir.Id}", Api.Json))!;
        audit.Items.Should().Contain(a => a.Action == "PayrollLine.MonthlySalary" && a.UserLogin == "bux", "audit «Oylik qatori · Oklad»");

        // Qo'lda kunlik (> 0) kartadan — ochiq qatorga ham; keyin oklad o'zgarsa qo'lda kunlik saqlanadi
        await PatchAsync(new UpdateEmployeeRequest(DailyRate: 200_000));
        (await LineAsync(oct)).Should().Match<PayrollLineDto>(l => l.DailyRate == 200_000 && l.DailyRateIsManual && l.Total == 4_000_000);
        await PatchAsync(new UpdateEmployeeRequest(MonthlySalary: 6_000_000));
        (await LineAsync(oct)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 6_000_000 && l.DailyRate == 200_000);
        (await LineAsync(sep)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 0 && l.DailyRate == 0, "yopiq oy o'zgarmaydi");

        // R9: qatordagi tahrir kartaga — avvalgidek
        line = await LineAsync(oct);
        await Ok<LineUpdateResponse>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(oct.Id, nodir.Id), new UpdateLineRequest(MonthlySalary: 7_000_000, RowVersion: line.RowVersion), Api.Json));
        (await Ok<List<EmployeeV2Dto>>(await _bux.GetAsync(ApiV2.Routes.Employees))).Single().MonthlySalary.Should().Be(7_000_000);
    }

    /// <summary>
    /// R9 (0.3.5): oklad o'zgarishi o'rnatma zonasidagi joriy oydan boshlab. Noyabr qayta ochilgan, dekabr ochiq. 30.11 18:59:59 UTC
    /// (Toshkentda 23:59:59) — joriy noyabr: noyabr qatoridagi tahrir → karta va dekabr ham. Bir soniyadan keyin (1-dekabr 00:00
    /// Toshkent) — joriy dekabr: karta → faqat dekabr; noyabr qatoridagi tahrir — faqat o'sha qator (karta va dekabr o'zgarmaydi).
    /// Audit izohida oylar.
    /// </summary>
    [Fact]
    public async Task Salary_changes_start_from_the_current_month_of_the_installation_zone()
    {
        var nov = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 11), Api.Json));
        var nodir = await CreateAsync("Нодир", salary: 6_000_000);
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(nov.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var dec = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 12), Api.Json));
        (await _admin.PostAsync(ApiV2.Routes.ReopenPeriod(nov.Id), null)).EnsureSuccessStatusCode();

        _server.Clock.Now = new DateTimeOffset(2026, 11, 30, 18, 59, 59, TimeSpan.Zero);
        var (bux, _) = await _server.LoginV2Async(_apiKey, "bux", "parol-123");
        async Task<PayrollLineDto> LineAsync(PeriodDto p) => (await Ok<PayrollPageDto>(await bux.GetAsync(ApiV2.Routes.Period(p.Id)))).Lines.Single();
        async Task SalaryAsync(long salary)
        {
            var card = (await Ok<List<EmployeeV2Dto>>(await bux.GetAsync(ApiV2.Routes.Employees))).Single();
            await Ok<EmployeeV2Dto>(await bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id), new UpdateEmployeeRequest(MonthlySalary: salary, RowVersion: card.RowVersion), Api.Json));
        }
        async Task<List<string?>> NotesAsync() => (await bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?employeeId={nodir.Id}", Api.Json))!
            .Items.Where(a => a.Action == "Employee.MonthlySalary").Select(a => a.Target).ToList();

        var first = await LineAsync(nov);
        await Ok<LineUpdateResponse>(await bux.PatchAsJsonAsync(ApiV2.Routes.Line(nov.Id, nodir.Id),
            new UpdateLineRequest(MonthlySalary: 7_000_000, RowVersion: first.RowVersion), Api.Json));
        (await Ok<List<EmployeeV2Dto>>(await bux.GetAsync(ApiV2.Routes.Employees))).Single().MonthlySalary.Should().Be(7_000_000, "joriy oy — noyabr: qator kartaga");
        (await LineAsync(dec)).MonthlySalary.Should().Be(7_000_000, "keyingi ochiq oy");
        (await NotesAsync()).Should().Equal("R9: karta va Noyabr 2026, Dekabr 2026");

        _server.Clock.Advance(TimeSpan.FromSeconds(1)); // 1-dekabr 00:00 Toshkent (UTC 30.11 19:00)
        await SalaryAsync(9_000_000);
        (await LineAsync(dec)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 9_000_000 && l.DailyRate == 300_000, "joriy oy — dekabr");
        (await LineAsync(nov)).MonthlySalary.Should().Be(7_000_000, "noyabr — o'tgan oy, ochiq bo'lsa ham");
        (await NotesAsync()).Should().HaveCount(2).And.Contain("R9: karta va Dekabr 2026");

        var novLine = await LineAsync(nov);
        await Ok<LineUpdateResponse>(await bux.PatchAsJsonAsync(ApiV2.Routes.Line(nov.Id, nodir.Id),
            new UpdateLineRequest(MonthlySalary: 7_500_000, RowVersion: novLine.RowVersion), Api.Json));
        (await LineAsync(nov)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 7_500_000 && l.DailyRate == 250_000);
        (await Ok<List<EmployeeV2Dto>>(await bux.GetAsync(ApiV2.Routes.Employees))).Single().MonthlySalary.Should().Be(9_000_000, "o'tgan oy qatori kartaga o'tmaydi");
        (await LineAsync(dec)).MonthlySalary.Should().Be(9_000_000);
        (await NotesAsync()).Should().HaveCount(2);
    }

    /// <summary>R9 (0.3.5): hisob usuli — qayta ochilgan sentyabr (joriy oktabr) qatori Daily va Jami'si o'sha; oktabr — Schedule.</summary>
    [Fact]
    public async Task Pay_mode_change_does_not_touch_a_reopened_earlier_month()
    {
        var sep = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 9), Api.Json));
        var nodir = await CreateAsync("Нодир", salary: 6_000_000);
        async Task<PayrollLineDto> LineAsync(PeriodDto p) => (await Ok<PayrollPageDto>(await _bux.GetAsync(ApiV2.Routes.Period(p.Id)))).Lines.Single();
        await Ok<LineUpdateResponse>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Line(sep.Id, nodir.Id),
            new UpdateLineRequest(DaysWorked: 10, RowVersion: (await LineAsync(sep)).RowVersion), Api.Json));
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(sep.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var oct = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        (await _admin.PostAsync(ApiV2.Routes.ReopenPeriod(sep.Id), null)).EnsureSuccessStatusCode();
        (await LineAsync(sep)).Total.Should().Be(2_000_000);

        var card = (await Ok<List<EmployeeV2Dto>>(await _bux.GetAsync(ApiV2.Routes.Employees))).Single();
        (await Ok<EmployeeV2Dto>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id),
            new UpdateEmployeeRequest(CalcMode: CalcMode.Schedule, RowVersion: card.RowVersion), Api.Json))).CalcMode.Should().Be(CalcMode.Schedule);

        (await LineAsync(sep)).Should().Match<PayrollLineDto>(l => l.CalcMode == CalcMode.Daily && l.Total == 2_000_000, "o'tgan oy — tegilmaydi");
        (await LineAsync(oct)).CalcMode.Should().Be(CalcMode.Schedule, "joriy oy");
    }

    [Fact]
    public async Task Legacy_v1_put_creates_staff_and_open_period_line()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var id = Guid.NewGuid();
        await TestServer.PutEmployeesAsync(_desktopKey, new EmployeeDto(id, "Жамшид", null, true, DateTimeOffset.UtcNow, TabelNo: "42"));
        var staff = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Single();
        staff.Should().Match<EmployeeV2Dto>(e => e.Id == id && e.FullName == "Жамшид" && e.TabelNo == "42" && e.MonthlySalary == 0);
        (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!.Lines.Should().ContainSingle(l => l.EmployeeId == id);

        await TestServer.PutEmployeesAsync(_desktopKey, new EmployeeDto(id, "Жамшид ака", null, false, DateTimeOffset.UtcNow, TabelNo: "42"));
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!.Single()
            .Should().Match<EmployeeV2Dto>(e => e.FullName == "Жамшид ака" && !e.IsActive);
    }

    [Fact]
    public async Task Schedules_assignment_overrides_drive_schedule_lines_and_phone_limit()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var schedules = (await _bux.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!;
        schedules.Should().HaveCount(3, "yangi o'rnatma seed'i");
        schedules[0].WeekDays.Should().Equal(1, 2, 3, 4, 5, 6);

        var created = await Ok<ScheduleDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Schedules,
            new SaveScheduleRequest("Du–Ju 09:00", ScheduleKind.Weekly, "09:00", 9 * 60, 60, [1, 2, 3, 4, 5]), Api.Json));
        created.Should().Match<ScheduleDto>(s => s.Start == "09:00" && s.WeekDays.SequenceEqual(new[] { 1, 2, 3, 4, 5 }) && !s.InUse);
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Schedules, new SaveScheduleRequest("x", ScheduleKind.Weekly, "09:00", 10, 0, [1]), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);

        var bekzod = await CreateAsync("Бекзод", CalcMode.Schedule, 8_000_000);
        await Ok<EmployeeV2Dto>(await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(bekzod.Id), new AssignScheduleRequest(created.Id, new DateOnly(2026, 10, 1)), Api.Json));
        (await PhoneEmployeesAsync()).Single(e => e.Id == bekzod.Id).MaxShiftMinutes.Should().Be(9 * 60 + (int)Api.ShiftPairingSlack.TotalMinutes, "H14");
        await ProblemAsync(await _bux.DeleteAsync(ApiV2.Routes.Schedule(created.Id)), HttpStatusCode.Conflict, ProblemCodes.Validation);

        // Bugun ishladi (09:00–18:00) → jadvalli qator (H10) jonli; reja: oktyabrda 22 ish kuni × 8 soat
        await ManualAsync(bekzod.Id, AttendanceType.In, At(12, 9));
        await ManualAsync(bekzod.Id, AttendanceType.Out, At(12, 18));
        _server.Clock.Now = At(12, 19);
        var line = (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!.Lines.Single();
        line.Should().Match<PayrollLineDto>(l => l.CalcMode == CalcMode.Schedule && l.WorkedMinutes == 8 * 60 && l.HourlyRate == 45_455 && l.Total == 363_636);

        // Shablon o'zgardi (10 soat) → telefon chegarasi va qator qayta hisoblanadi; eski rowVersion — 409
        var fresh = (await _bux.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.Single(s => s.Id == created.Id);
        fresh.InUse.Should().BeTrue();
        await Ok<ScheduleDto>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Schedule(created.Id),
            new SaveScheduleRequest("Du–Ju 09:00", ScheduleKind.Weekly, "09:00", 10 * 60, 60, [1, 2, 3, 4, 5], RowVersion: fresh.RowVersion), Api.Json));
        await ProblemAsync(await _bux.PatchAsJsonAsync(ApiV2.Routes.Schedule(created.Id),
            new SaveScheduleRequest("x", ScheduleKind.Weekly, "09:00", 60, 0, [1], RowVersion: fresh.RowVersion), Api.Json), HttpStatusCode.Conflict, ProblemCodes.RowConflict);
        (await PhoneEmployeesAsync()).Single(e => e.Id == bekzod.Id).MaxShiftMinutes.Should().Be(10 * 60 + (int)Api.ShiftPairingSlack.TotalMinutes);

        // Kun istisnosi: izoh majburiy; sababli kun (to'lanadigan) → holat Excused
        await ProblemAsync(await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeDay(bekzod.Id, new DateOnly(2026, 10, 13)), new DayOverrideRequest(DayOverrideKind.Excused, Paid: true), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);
        (await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeDay(bekzod.Id, new DateOnly(2026, 10, 13)), new DayOverrideRequest(DayOverrideKind.Excused, Paid: true, Note: "kasal"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeDay(bekzod.Id, new DateOnly(2026, 10, 14)), new DayOverrideRequest(DayOverrideKind.Off, Note: "dam"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var month = (await _rahbar.GetFromJsonAsync<AttendanceMonthDto>(ApiV2.Routes.Attendance + "?year=2026&month=10", Api.Json))!;
        var days = month.Employees.Single().Days;
        days.Single(d => d.Date.Day == 12).Should().Be(new AttendanceDayDto(new DateOnly(2026, 10, 12), DayStatus.Partial, 480, null, "09:00–19:00", true, false),
            "10 soatlik smenada 8 soat (9 rejadan 89 %) — sariq");
        days.Single(d => d.Date.Day == 13).Should().Match<AttendanceDayDto>(d => d.Status == DayStatus.Excused && d.ExcusedPaid == true && d.HasOverride);
        days.Single(d => d.Date.Day == 14).Should().Match<AttendanceDayDto>(d => d.Status == DayStatus.Off && d.ExcusedPaid == null && d.HasOverride);
        days.Single(d => d.Date.Day == 11).HasOverride.Should().BeFalse("haftalik dam — istisno emas");
        days.Single(d => d.Date.Day == 15).Status.Should().Be(DayStatus.NotStarted, "kelajak — boshlanmagan");
        days.Single(d => d.Date.Day == 11).Status.Should().Be(DayStatus.Off, "yakshanba");
        (await _bux.DeleteAsync(ApiV2.Routes.EmployeeDay(bekzod.Id, new DateOnly(2026, 10, 14)))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "izohsiz");
        (await _bux.DeleteAsync(ApiV2.Routes.EmployeeDay(bekzod.Id, new DateOnly(2026, 10, 14)) + "?note=xato")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeDay(bekzod.Id, new DateOnly(2026, 10, 13)), new DayOverrideRequest(DayOverrideKind.Excused, Paid: false, Note: "o'z hisobidan"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        days = (await _rahbar.GetFromJsonAsync<AttendanceMonthDto>(ApiV2.Routes.Attendance + "?year=2026&month=10", Api.Json))!.Employees.Single().Days;
        days.Single(d => d.Date.Day == 13).ExcusedPaid.Should().BeFalse("to'lanmaydigan sababli kun");
        days.Single(d => d.Date.Day == 14).Should().Match<AttendanceDayDto>(d => d.Status != DayStatus.Off && !d.HasOverride, "istisno olib tashlandi");

        // B2.6 (c): vedomost qatorida PDF «Shartlar» — jadval nomi, reja, asosiy/ortiqcha, aniq stavka; sababli kun to'lanmaydi
        var row = (await _rahbar.GetFromJsonAsync<PaySheetDto>(ApiV2.Routes.Sheet(period.Id), Api.Json))!.Rows.Single();
        row.Should().Match<PaySheetRowDto>(r => r.ScheduleName == "Du–Ju 09:00" && r.PlannedDays == 22 && r.PlannedMinutes == 22 * 9 * 60
                                                && r.BasePay + r.OvertimePay == r.Total && r.BasePay > 0
                                                && r.HourlyRateExact == 8_000_000m / (22 * 9 * 60) * 60);
        row.Days.Single(d => d.Date.Day == 13).Should().Match<PaySheetDayDto>(d => d.Excused && d.ExcusedPaid == false);
        row.Days.Single(d => d.Date.Day == 12).ExcusedPaid.Should().BeNull();
    }

    [Fact]
    public async Task Manual_events_today_pending_void_and_phone_sync()
    {
        var olim = await CreateAsync("Олим ака");
        var sanjar = await CreateAsync("Санжар");
        var sardor = await CreateAsync("Сардор");
        var nodir = await CreateAsync("Нодир");
        _server.Clock.Now = At(12, 15);

        await ManualAsync(olim.Id, AttendanceType.In, At(12, 8));                // ichkarida
        await ManualAsync(sanjar.Id, AttendanceType.In, At(12, 7));
        await ManualAsync(sanjar.Id, AttendanceType.Out, At(12, 12, 30));       // ketdi
        await ManualAsync(sardor.Id, AttendanceType.In, At(10, 8));             // 10-okt: ketdi yo'q → tasdiqlash kerak
        var orphan = await ManualAsync(nodir.Id, AttendanceType.Out, At(11, 18), "eshik"); // yetim Out

        var month = (await _rahbar.GetFromJsonAsync<AttendanceMonthDto>(ApiV2.Routes.Attendance + "?year=2026&month=10", Api.Json))!;
        month.Employees.Single(e => e.EmployeeId == olim.Id).Days.Single(d => d.Date.Day == 12).Status.Should().Be(DayStatus.Inside);
        month.Employees.Single(e => e.EmployeeId == sanjar.Id).Days.Single(d => d.Date.Day == 12).Status.Should().Be(DayStatus.Partial, "5,5 soat");
        var today = (await _qorovul.GetFromJsonAsync<TodayDto>(ApiV2.Routes.AttendanceToday, Api.Json))!;
        today.Inside.Should().ContainSingle(x => x.EmployeeId == olim.Id && x.Since == At(12, 8));
        today.Left.Should().ContainSingle(x => x.EmployeeId == sanjar.Id && x.Minutes == 330);
        today.Absent.Select(x => x.FullName).Should().BeEquivalentTo(["Сардор", "Нодир"]);
        await ProblemAsync(await _qorovul.GetAsync(ApiV2.Routes.Attendance + "?year=2026&month=10"), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await _qorovul.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(olim.Id, AttendanceType.Out, At(12, 15)), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);

        var pending = (await _bux.GetFromJsonAsync<List<PendingEventDto>>(ApiV2.Routes.AttendancePending, Api.Json))!;
        pending.Select(p => (p.FullName, p.Kind)).Should().BeEquivalentTo([("Сардор", PendingKind.OpenNoOut), ("Нодир", PendingKind.OrphanOut)]);
        pending.Single(p => p.Kind == PendingKind.OrphanOut).Event.Should().Match<EventV2Dto>(e => e.Source == "qo'lda" && e.IsManual && e.Note == "eshik");

        // Bekor qilish: sabab majburiy; takror — 409; tasdiqlash ro'yxatidan chiqadi; kun tafsilotida bekor qilingan ko'rinadi
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.VoidEvent(orphan.Id), new VoidEventRequest(" "), Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);
        (await Ok<EventV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.VoidEvent(orphan.Id), new VoidEventRequest("xato bosilgan"), Api.Json))).IsVoided.Should().BeTrue();
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.VoidEvent(orphan.Id), new VoidEventRequest("yana"), Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);
        (await _bux.GetFromJsonAsync<List<PendingEventDto>>(ApiV2.Routes.AttendancePending, Api.Json))!.Should().ContainSingle(p => p.FullName == "Сардор");
        var detail = (await _rahbar.GetFromJsonAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={nodir.Id}&date=2026-10-11", Api.Json))!;
        detail.Events.Should().ContainSingle(e => e.IsVoided && e.VoidReason == "xato bosilgan");
        var sanjarDay = (await _rahbar.GetFromJsonAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={sanjar.Id}&date=2026-10-12", Api.Json))!;
        sanjarDay.Should().Match<DayDetailDto>(d => d.Events.Count == 2 && d.Pairs.Count == 1 && d.WorkedMinutes == 330);

        // Telefon (v1 sinceSeq) qo'lda voqealarni va bekor qilishni ko'radi
        var (phone, _) = await _server.PairAsync(_desktopKey, _installation);
        var events = (await phone.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0", Api.Json))!;
        events.Events.Should().HaveCount(5).And.ContainSingle(e => e.Id == orphan.Id && e.IsVoided);

        // Audit: qo'lda va bekor qilish, kim — bux
        var audit = (await _bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?employeeId={nodir.Id}", Api.Json))!;
        audit.Items.Select(a => a.Action).Should().Contain(["AttendanceEvent.Added", "AttendanceEvent.Voided"]);
        audit.Items.Should().OnlyContain(a => a.UserLogin == "bux" || a.Action.StartsWith("Employee"));
    }

    /// <summary>
    /// B4 (2b): «boshqa smena» istisnosi tanaffussiz (0) yozilardi — shablon vaqtidagi istisno rejani 60 daqiqaga oshirardi.
    /// BreakMinutes null — shablon tanaffusi (H13.3), 0 — tanaffussiz, aniq qiymat — o'sha; smenadan uzun — 400.
    /// </summary>
    [Fact]
    public async Task Shift_override_keeps_the_template_break_unless_one_is_given()
    {
        var period = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var schedule = await Ok<ScheduleDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Schedules,
            new SaveScheduleRequest("Du–Ju 09:00", ScheduleKind.Weekly, "09:00", 9 * 60, 60, [1, 2, 3, 4, 5]), Api.Json));
        var employee = await CreateAsync("Sinov Xodim", CalcMode.Schedule);
        (await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(employee.Id), new AssignScheduleRequest(schedule.Id, new DateOnly(2026, 10, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        async Task<int> PlanAsync() =>
            (await _rahbar.GetFromJsonAsync<PaySheetDto>(ApiV2.Routes.Sheet(period.Id), Api.Json))!.Rows.Single().PlannedMinutes;
        Task<HttpResponseMessage> ShiftAsync(int? breakMinutes) =>
            _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeDay(employee.Id, new DateOnly(2026, 10, 15)),
                new DayOverrideRequest(DayOverrideKind.Shift, Start: "09:00", DurationMinutes: 9 * 60, Note: "almashdi", BreakMinutes: breakMinutes), Api.Json);

        (await PlanAsync()).Should().Be(10_560, "22 ish kuni × (9 soat − 1 soat tanaffus)");

        (await ShiftAsync(null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PlanAsync()).Should().Be(10_560, "shablon vaqtidagi istisno — tanaffus shablondan, reja o'zgarmaydi");

        (await ShiftAsync(0)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PlanAsync()).Should().Be(10_620, "aniq tanaffussiz");

        (await ShiftAsync(30)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PlanAsync()).Should().Be(10_590);

        (await ProblemAsync(await ShiftAsync(9 * 60), HttpStatusCode.BadRequest, ProblemCodes.Validation)).Detail.Should().Be("InvalidSchedule");
        (await PlanAsync()).Should().Be(10_590, "rad etilgan so'rov hech narsani o'zgartirmaydi");
    }

    [Fact]
    public async Task Absent_after_minutes_is_saved_validated_and_moves_today_from_late_to_absent()
    {
        var settings = (await _rahbar.GetFromJsonAsync<SettingsDto>(ApiV2.Routes.Settings, Api.Json))!;
        settings.Policy.AbsentAfterMinutes.Should().Be(60, "standart");
        foreach (var bad in new[] { 0, -5, 24 * 60 + 1 })
            await ProblemAsync(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(
                Policy: settings.Policy with { AbsentAfterMinutes = bad }, RowVersion: settings.RowVersion), Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);
        var updated = await Ok<SettingsDto>(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(
            Policy: settings.Policy with { GreenPercent = null, AbsentAfterMinutes = null }, RowVersion: settings.RowVersion), Api.Json));
        updated.Policy.AbsentAfterMinutes.Should().Be(60, "berilmasa — o'zgarmaydi");

        var sardor = await CreateAsync("Сардор", CalcMode.Schedule);
        var daytime = (await _rahbar.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        (await _bux.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(sardor.Id), new AssignScheduleRequest(daytime.Id, new DateOnly(2026, 10, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        _server.Clock.Now = At(12, 8, 30); // dushanba, smena 08:00 — 30 daqiqa kechikmoqda
        var today = (await _qorovul.GetFromJsonAsync<TodayDto>(ApiV2.Routes.AttendanceToday, Api.Json))!;
        today.Late.Should().ContainSingle(x => x.EmployeeId == sardor.Id && x.Minutes == 30);
        today.Absent.Should().NotContain(x => x.EmployeeId == sardor.Id);

        updated = await Ok<SettingsDto>(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(
            Policy: updated.Policy with { AbsentAfterMinutes = 20 }, RowVersion: updated.RowVersion), Api.Json));
        updated.Policy.AbsentAfterMinutes.Should().Be(20);
        today = (await _qorovul.GetFromJsonAsync<TodayDto>(ApiV2.Routes.AttendanceToday, Api.Json))!;
        today.Absent.Should().ContainSingle(x => x.EmployeeId == sardor.Id, "20 daqiqadan oshdi — «Kelmadi»");
        today.Late.Should().BeEmpty();
    }

    [Fact]
    public async Task Branch_delete_only_when_unused()
    {
        var empty = await Ok<BranchDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Branches, new CreateBranchRequest("Bo'sh"), Api.Json));
        var used = await Ok<BranchDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Branches, new CreateBranchRequest("Band"), Api.Json));
        var nodir = await CreateAsync("Нодир");
        (await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(nodir.Id), new UpdateEmployeeRequest(BranchId: used.Id, RowVersion: nodir.RowVersion), Api.Json))
            .EnsureSuccessStatusCode();

        await ProblemAsync(await _rahbar.DeleteAsync(ApiV2.Routes.Branch(empty.Id)), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        var problem = await ProblemAsync(await _bux.DeleteAsync(ApiV2.Routes.Branch(used.Id)), HttpStatusCode.Conflict, ProblemCodes.Validation);
        problem.Detail.Should().Be("BranchInUse");
        problem.Title.Should().Contain("avval xodimlarni boshqa tarmoqqa");
        (await _bux.DeleteAsync(ApiV2.Routes.Branch(empty.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ProblemAsync(await _bux.DeleteAsync(ApiV2.Routes.Branch(empty.Id)), HttpStatusCode.NotFound, ProblemCodes.NotFound);
        (await _rahbar.GetFromJsonAsync<List<BranchDto>>(ApiV2.Routes.Branches, Api.Json))!.Select(b => b.Id).Should().Contain(used.Id).And.NotContain(empty.Id);
    }

    [Fact]
    public async Task Settings_branches_audit_paging_and_face()
    {
        var settings = (await _rahbar.GetFromJsonAsync<SettingsDto>(ApiV2.Routes.Settings, Api.Json))!;
        settings.Should().Match<SettingsDto>(s => s.CompanyName == "Korxona" && s.DaysInMonth == 30 && s.Policy.GraceMinutes == 5 && s.Policy.OvertimeMode == OvertimeMode.None
                                                  && s.Policy.GreenPercent == 95 && s.Policy.YellowPercent == 75);
        await ProblemAsync(await _bux.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(DaysInMonth: 26, RowVersion: settings.RowVersion), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        var updated = await Ok<SettingsDto>(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings,
            new UpdateSettingsRequest(DaysInMonth: 26, Policy: new SettingsPolicyDto(10, OvertimeMode.Coefficient, 1.5m), RowVersion: settings.RowVersion), Api.Json));
        updated.Should().Match<SettingsDto>(s => s.DaysInMonth == 26 && s.Policy.OvertimeMode == OvertimeMode.Coefficient && s.Policy.OvertimeCoefficient == 1.5m
                                                 && s.Policy.GreenPercent == 95 && s.Policy.YellowPercent == 75, "foizlar berilmasa — o'zgarmaydi");
        // H12 foizlari: 0 ≤ sariq < yashil ≤ 100
        foreach (var (green, yellow) in new (int?, int?)[] { (101, null), (80, 80), (null, 96), (90, -1) })
            await ProblemAsync(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(
                Policy: updated.Policy with { GreenPercent = green, YellowPercent = yellow }, RowVersion: updated.RowVersion), Api.Json), HttpStatusCode.BadRequest, ProblemCodes.Validation);
        updated = await Ok<SettingsDto>(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(
            Policy: updated.Policy with { GreenPercent = 90, YellowPercent = 60 }, RowVersion: updated.RowVersion), Api.Json));
        (updated.Policy.GreenPercent, updated.Policy.YellowPercent, updated.Policy.OvertimeCoefficient).Should().Be((90, 60, 1.5m));
        await ProblemAsync(await _admin.PutAsJsonAsync(ApiV2.Routes.Settings, new UpdateSettingsRequest(HoursPerDay: 9, RowVersion: settings.RowVersion), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.RowConflict);
        (await CreateAsync("Алишер", salary: 2_600_000)).DailyRate.Should().Be(100_000, "R1: ÷ 26");

        // Tarmoqlar
        var branch = await Ok<BranchDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Branches, new CreateBranchRequest("3-sex"), Api.Json));
        branch.SortOrder.Should().Be(3);
        await ProblemAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Branches, new CreateBranchRequest("3-SEX"), Api.Json), HttpStatusCode.Conflict, ProblemCodes.Validation);
        (await Ok<BranchDto>(await _bux.PatchAsJsonAsync(ApiV2.Routes.Branch(branch.Id), new UpdateBranchRequest(Name: "Sex 3", RowVersion: branch.RowVersion), Api.Json)))
            .Name.Should().Be("Sex 3");

        // Audit sahifalash: eng yangisidan, kursor bilan to'liq aylanadi, takrorsiz
        var seen = new List<AuditEntryDto>();
        string? next = null;
        do
        {
            var page = (await _admin.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?limit=3{(next is null ? "" : "&after=" + next)}", Api.Json))!;
            page.Items.Count.Should().BeLessThanOrEqualTo(3);
            seen.AddRange(page.Items);
            next = page.Next;
        } while (next is not null);
        seen.Select(a => a.Id).Should().OnlyHaveUniqueItems().And.BeInDescendingOrder();
        seen.Select(a => a.At).Should().BeInDescendingOrder();
        seen.Should().Contain(a => a.Action == "Settings.DaysInMonth" && a.OldValue == "30" && a.NewValue == "26" && a.UserLogin == "admin");
        seen.Should().Contain(a => a.Action == "Branch.Name" && a.NewValue == "Sex 3");
        await ProblemAsync(await _rahbar.GetAsync(ApiV2.Routes.Audit), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);

        // Yuz: JPEG PUT → GET → DELETE
        var alisher = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Single();
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
        var content = new ByteArrayContent(jpeg);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        (await _bux.PutAsync(ApiV2.Routes.EmployeeFace(alisher.Id), content)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _rahbar.GetByteArrayAsync(ApiV2.Routes.EmployeeFace(alisher.Id))).Should().Equal(jpeg);
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Single().HasFace.Should().BeTrue();
        await ProblemAsync(await _bux.PutAsync(ApiV2.Routes.EmployeeFace(alisher.Id), new ByteArrayContent([1, 2, 3, 4])), HttpStatusCode.BadRequest, ProblemCodes.Validation);
        (await _bux.DeleteAsync(ApiV2.Routes.EmployeeFace(alisher.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _rahbar.GetAsync(ApiV2.Routes.EmployeeFace(alisher.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
