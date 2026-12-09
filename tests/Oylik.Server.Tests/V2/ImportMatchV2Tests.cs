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
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _server.Clock.Now = new DateTimeOffset(2026, 10, 14, 10, 0, 0, TimeSpan.FromHours(5));
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        _admin = admin;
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

    private async Task<EmployeeV2Dto> CreateAsync(string name, long salary = 6_000_000, string? tabel = null) =>
        await Ok<EmployeeV2Dto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name, MonthlySalary: salary, TabelNo: tabel), Api.Json));

    private async Task<EmployeeV2Dto> CardAsync(Guid id) =>
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!.Single(e => e.Id == id);

    private async Task<ImportResponse> ImportAsync(bool employeesOnly, params ImportRowDto[] rows) =>
        await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 9, rows, EmployeesOnly: employeesOnly), Api.Json));

    private async Task<PayrollPageDto> SeptemberAsync()
    {
        var period = (await _bux.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single(p => p.Month == 9);
        return (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!;
    }

    /// <summary>
    /// H2: oy faylini qayta import qilish avansni ikkilantirmaydi — qatorning «Excel'dan» avansi (1-kun) yangilanadi (audit eski→yangi),
    /// fayldagi 0 — o'chiriladi; avvalgi importlar takrorlagan «Excel'dan» avanslari bittaga yig'iladi; qo'lda kiritilgan avans o'zgarmaydi;
    /// yopiq oy — 409.
    /// </summary>
    [Fact]
    public async Task Reimporting_a_month_updates_the_excel_advance_instead_of_adding_another()
    {
        var employee = await CreateAsync("Sinov Avans");
        static ImportRowDto Row(long advance) => new("Sinov Avans", 6_000_000, 200_000, 20, Advance: advance);
        async Task<List<AdvanceDto>> AdvancesAsync()
        {
            var period = (await _bux.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single(p => p.Month == 9);
            return (await _bux.GetFromJsonAsync<List<AdvanceDto>>(ApiV2.Routes.PeriodAdvances(period.Id), Api.Json))!.Where(a => a.EmployeeId == employee.Id)
                .OrderBy(a => a.CreatedAt).ToList();
        }

        await ImportAsync(false, Row(500_000));
        await ImportAsync(false, Row(500_000));
        var excel = (await AdvancesAsync()).Should().ContainSingle("ikkinchi import avansni qo'shmaydi").Subject;
        excel.Should().Match<AdvanceDto>(a => a.Amount == 500_000 && a.Date == new DateOnly(2026, 9, 1) && a.Note == "Excel'dan");

        var september = (await _bux.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single(p => p.Month == 9);
        await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(september.Id),
            new CreateAdvanceRequest(employee.Id, new DateOnly(2026, 9, 1), 100_000, "Qo'lda"), Api.Json));
        await ImportAsync(false, Row(700_000));
        var advances = await AdvancesAsync();
        advances.Should().HaveCount(2);
        advances.Single(a => a.Id == excel.Id).Amount.Should().Be(700_000, "o'sha yozuv yangilanadi");
        advances.Single(a => a.Id != excel.Id).Should().Match<AdvanceDto>(a => a.Amount == 100_000 && a.Note == "Qo'lda", "qo'lda kiritilgan avansga tegilmaydi");
        var audit = (await _bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?limit=500", Api.Json))!.Items;
        audit.Should().ContainSingle(a => a.Action == "Advance.Amount" && a.OldValue == Oylik.Core.Domain.NumberText.Money(500_000)
            && a.NewValue == Oylik.Core.Domain.NumberText.Money(700_000));

        await ImportAsync(false, Row(0));
        (await AdvancesAsync()).Should().ContainSingle().Which.Note.Should().Be("Qo'lda", "fayldagi 0 — Excel avansi o'chiriladi");
        audit = (await _bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?limit=500", Api.Json))!.Items;
        audit.Should().ContainSingle(a => a.Action == "Advance.Amount" && a.OldValue == Oylik.Core.Domain.NumberText.Money(700_000) && a.NewValue == null);

        // Eski xato qoldig'i: bir nechta «Excel'dan» avansi (1-kun) — keyingi import bittaga yig'adi (fayl summasi); boshqa kundagisi — qo'lda
        foreach (var (day, amount) in new[] { (1, 200_000L), (1, 200_000L), (15, 50_000L) })
            await Ok<AdvanceDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.PeriodAdvances(september.Id),
                new CreateAdvanceRequest(employee.Id, new DateOnly(2026, 9, day), amount, "Excel'dan"), Api.Json));
        await ImportAsync(false, Row(300_000));
        (await AdvancesAsync()).Select(a => (a.Date.Day, a.Amount, a.Note)).Should().BeEquivalentTo(
            [(1, 100_000L, "Qo'lda"), (1, 300_000L, "Excel'dan"), (15, 50_000L, "Excel'dan")]);

        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(september.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var closed = await _bux.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 9, [Row(900_000)]), Api.Json);
        closed.StatusCode.Should().Be(HttpStatusCode.Conflict, await closed.Content.ReadAsStringAsync());
        (await AdvancesAsync()).Select(a => a.Amount).Should().BeEquivalentTo([100_000L, 300_000L, 50_000L]);
    }

    /// <summary>
    /// X: ism — NameMatch kaliti bilan (terminaldan lotin, Excel'da kirill — bitta xodim; harf/so'z tartibi farqsiz); q/k farqi — boshqa
    /// odam (yangi); bitta kalitga ikki faol xodim — bog'lanmaydi va yaratilmaydi, ogohlantirish.
    /// </summary>
    [Fact]
    public async Task Names_match_across_scripts_and_word_order_but_not_q_and_k()
    {
        var vali = await CreateAsync("Valiyev Ali");
        await CreateAsync("Qodirov Sinov");
        await CreateAsync("Sinov Ikki");
        await CreateAsync("Ikki Sinov");
        var before = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!.Count;

        var res = await ImportAsync(false,
            new ImportRowDto("ВАЛИЕВ АЛИ", 5_000_000, 0, 10),
            new ImportRowDto("Kodirov Sinov", 4_000_000, 0, 10),
            new ImportRowDto("Синов Икки", 3_000_000, 0, 10),
            new ImportRowDto("Ali Valiyev", 1_000_000, 0, 1),
            new ImportRowDto("Yangi Odam", 2_000_000, 0, 5),
            new ImportRowDto("Одам Янги", 2_500_000, 0, 6));
        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 2 && r.LinesWritten == 3 && r.Skipped == 3);
        res.Warnings.Should().Contain(w => w.Contains("«Синов Икки»") && w.Contains("2 ta"), "bitta kalitga ikki xodim — noaniq")
            .And.Contain(w => w.Contains("«Ali Valiyev»") && w.Contains("takror"), "shu fayldagi kirill qator bilan bir odam")
            .And.Contain(w => w.Contains("«Одам Янги»") && w.Contains("takror"), "fayldagi yangi ism ham kalit bilan — ikkinchi yaratilmaydi");

        var staff = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!;
        staff.Should().HaveCount(before + 2).And.ContainSingle(e => e.FullName == "Kodirov Sinov", "q/k — boshqa ism")
            .And.ContainSingle(e => e.FullName == "Yangi Odam").And.NotContain(e => e.FullName == "Одам Янги");
        var lines = (await SeptemberAsync()).Lines;
        lines.Single(l => l.EmployeeId == vali.Id).MonthlySalary.Should().Be(5_000_000, "kirill qator lotin xodimga bog'landi");
        lines.Should().NotContain(l => l.MonthlySalary == 3_000_000, "noaniq qator hech kimga yozilmadi");
    }

    /// <summary>
    /// R9.3: joriy oy (oktabr; soat 12.10) importi — qatordagi tahrir kabi: qator, karta va keyingi ochiq oy (noyabr) qatori;
    /// fayldagi kunlik oklad ÷30 dan farq qilsa — kartada qo'lda. O'tgan oy importi kartaga tegmaydi — keyingi test.
    /// </summary>
    [Fact]
    public async Task Current_month_file_updates_the_card_and_later_open_months()
    {
        var oct = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var vali = await CreateAsync("Valiyev Ali", salary: 6_000_000);
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(oct.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var nov = await Ok<PeriodDto>(await _bux.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 11), Api.Json));
        (await _admin.PostAsync(ApiV2.Routes.ReopenPeriod(oct.Id), null)).EnsureSuccessStatusCode();
        async Task<PayrollLineDto> LineAsync(PeriodDto p) =>
            (await _bux.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(p.Id), Api.Json))!.Lines.Single(l => l.EmployeeId == vali.Id);

        var res = await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import,
            new ImportRequest(2026, 10, [new ImportRowDto("Valiyev Ali", 9_000_000, 300_000, 10)]), Api.Json));
        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 0 && r.EmployeesUpdated == 1 && r.LinesWritten == 1);
        (await CardAsync(vali.Id)).Should().Match<EmployeeV2Dto>(e => e.MonthlySalary == 9_000_000 && e.DailyRate == 300_000 && !e.DailyRateIsManual);
        (await LineAsync(oct)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 9_000_000 && l.DaysWorked == 10);
        (await LineAsync(nov)).Should().Match<PayrollLineDto>(l => l.MonthlySalary == 9_000_000 && l.DailyRate == 300_000, "keyingi ochiq oy");

        res = await Ok<ImportResponse>(await _bux.PostAsJsonAsync(ApiV2.Routes.Import,
            new ImportRequest(2026, 10, [new ImportRowDto("Valiyev Ali", 9_000_000, 250_000, 10)]), Api.Json));
        res.EmployeesUpdated.Should().Be(1);
        (await CardAsync(vali.Id)).Should().Match<EmployeeV2Dto>(e => e.DailyRate == 250_000 && e.DailyRateIsManual, "fayldagi kunlik ÷30 emas — qo'lda");
        (await LineAsync(nov)).DailyRate.Should().Be(250_000);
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

    /// <summary>
    /// B4 (2d-2): qatorda tabel bo'lsa — avval tabel (yagona bo'lsa o'sha xodim, ism farqi — ogohlantirish), keyin ism. Takror — xodim
    /// bo'yicha: bir xil ismli ikki xodim tabel bilan ikkalasi ham to'g'ri bog'lanadi, bitta xodimga ikkinchi qator o'tkaziladi.
    /// </summary>
    /// <summary>
    /// 0.3.4: Excel importidagi yangi xodim tabeli — Xodimlar bilan bir qoida: fayldagi bo'sh raqam o'zi, aks holda 1..999 999 dagi
    /// eng kattasi + 1 (qo'lda 1000001 bo'lsa ham keyingisi oraliqdan); oraliq tugasa — butun import xato, hech narsa saqlanmaydi.
    /// </summary>
    [Fact]
    public async Task New_employees_from_the_file_get_the_same_auto_tabel_as_the_employees_page()
    {
        (await CreateAsync("Sinov A")).TabelNo.Should().Be("1");
        (await CreateAsync("Sinov B", tabel: "1000001")).TabelNo.Should().Be("1000001");

        var res = await ImportAsync(true,
            new ImportRowDto("Sinov C", 3_000_000, 100_000, 0),
            new ImportRowDto("Sinov D", 3_000_000, 100_000, 0, TabelNo: "2000000"), // fayldagi bo'sh raqam — o'zi
            new ImportRowDto("Sinov E", 3_000_000, 100_000, 0, TabelNo: "1000001"), // band (Sinov B) — tabel bo'yicha bog'lanadi
            new ImportRowDto("Sinov F", 3_000_000, 100_000, 0));
        res.EmployeesCreated.Should().Be(3);
        var cards = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!;
        cards.Select(e => (e.FullName, e.TabelNo)).Should().BeEquivalentTo(new[]
        {
            ("Sinov A", "1"), ("Sinov B", "1000001"), ("Sinov C", "2"), ("Sinov D", "2000000"), ("Sinov F", "3"),
        }, "1000002/2000001 emas — oraliqdagi keyingisi");
        (await CreateAsync("Sinov G")).TabelNo.Should().Be("4", "Xodimlar ham shu ketma-ketlikdan");

        (await CreateAsync("Sinov H", tabel: "999999")).TabelNo.Should().Be("999999");
        var failed = await _bux.PostAsJsonAsync(ApiV2.Routes.Import, new ImportRequest(2026, 9,
            [new ImportRowDto("Sinov I", 3_000_000, 100_000, 0, TabelNo: "500"), new ImportRowDto("Sinov J", 3_000_000, 100_000, 0)],
            EmployeesOnly: true), Api.Json);
        failed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = (await failed.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!;
        (problem.Code, problem.Title).Should().Be((ProblemCodes.Validation,
            "2-qator: «Sinov J» — Avtomatik tabel raqamlari tugadi (1–999 999) — raqamni qo'lda kiriting."));
        (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Select(e => e.FullName)
            .Should().NotContain(["Sinov I", "Sinov J"], "xato import hech narsa saqlamaydi");
    }

    [Fact]
    public async Task Tabel_number_is_matched_before_the_name()
    {
        var twinA = await CreateAsync("Test B", tabel: "101");
        var twinB = await CreateAsync("Test B", tabel: "102");
        var single = await CreateAsync("Test C", tabel: "103");

        var res = await ImportAsync(false,
            new ImportRowDto("Test B", 3_000_000, 100_000, 5, TabelNo: "101"),
            new ImportRowDto("test b", 3_000_000, 100_000, 7, TabelNo: " 102 "),
            new ImportRowDto("Boshqa Ism", 3_000_000, 100_000, 9, TabelNo: "101"), // shu xodimga ikkinchi qator — takror
            new ImportRowDto("Test C", 3_000_000, 100_000, 3, TabelNo: "999"), // tabel yo'q — ism bo'yicha
            new ImportRowDto("Test D", 3_000_000, 100_000, 1, TabelNo: "150"),
            new ImportRowDto("Test D", 3_000_000, 100_000, 2, TabelNo: "151"), // bir xil ism, boshqa tabel — alohida xodim
            new ImportRowDto("Test D", 3_000_000, 100_000, 4, TabelNo: "150"), // shu fayldagi yangi xodim — takror
            new ImportRowDto("Test D", 3_000_000, 100_000, 6)); // tabelsiz, shu fayldagi yangi ism — takror

        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 2 && r.LinesWritten == 5 && r.Skipped == 3);
        res.Warnings.Should().HaveCount(4)
            .And.Contain(w => w.StartsWith("3-qator") && w.Contains("takror"))
            .And.Contain(w => w.StartsWith("4-qator") && w.Contains("tabel 999 topilmadi"))
            .And.Contain(w => w.StartsWith("7-qator") && w.Contains("takror"))
            .And.Contain(w => w.StartsWith("8-qator") && w.Contains("takror"));
        var page = await SeptemberAsync();
        page.Lines.Single(l => l.EmployeeId == twinA.Id).DaysWorked.Should().Be(5, "takror qator ustidan yozmadi");
        page.Lines.Single(l => l.EmployeeId == twinB.Id).DaysWorked.Should().Be(7, "bir xil ismli ikkinchi xodim — o'z tabeli bilan");
        page.Lines.Single(l => l.EmployeeId == single.Id).DaysWorked.Should().Be(3);
        var cards = await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json);
        cards!.Where(e => e.FullName == "Test D").Select(e => e.TabelNo).Should().BeEquivalentTo(["150", "151"]);
        page.Lines.Where(l => l.FullName == "Test D").Select(l => l.DaysWorked).Should().BeEquivalentTo([1m, 2m]);

        // Ism farqi — tabel bo'yicha bog'lanadi, ogohlantirish bilan; tabelsiz — bazadagi ikki «Test B» noaniq
        res = await ImportAsync(false,
            new ImportRowDto("Boshqa Ism", 3_000_000, 100_000, 10, TabelNo: "102"),
            new ImportRowDto("Test B", 3_000_000, 100_000, 11));
        res.Should().Match<ImportResponse>(r => r.EmployeesCreated == 0 && r.LinesWritten == 1 && r.Skipped == 1);
        res.Warnings.Should().Contain(w => w.StartsWith("1-qator") && w.Contains("tabel 102") && w.Contains("«Test B»"))
            .And.Contain(w => w.StartsWith("2-qator") && w.Contains("2 ta"));
        (await SeptemberAsync()).Lines.Single(l => l.EmployeeId == twinB.Id).DaysWorked.Should().Be(10);
    }
}
