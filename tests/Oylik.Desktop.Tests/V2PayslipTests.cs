using Avalonia.Headless.XUnit;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services.Payslips;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;
using CalcMode = Oylik.Contracts.V2.CalcMode;
using ScheduleKind = Oylik.Contracts.V2.ScheduleKind;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.Tests;

/// <summary>B2.6 (c) / TZ 5.11: hisob varaqasi va vedomost — PaySheetDto serverdan → PDF modeli (eski PayslipPdf), 3 tilda chiziladi.</summary>
public sealed class V2PayslipTests : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly ScriptedDialogs _dialogs = new();
    private readonly List<(string Title, IReadOnlyList<PayslipModel> Slips, PayrollSheetModel? Sheet, string File)> _shown = [];
    private string _apiKey = "";
    private string _password = "";
    private OylikApi _admin = null!;
    private Guid _sardor;

    public async Task InitializeAsync()
    {
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _admin = await ApiAsync("admin", _password, "admin-pc");
        await _admin.PostAsync<BranchDto>(ApiV2.Routes.Branches, new CreateBranchRequest("Ombor"));
        await _admin.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Олим ака", 6_000_000, 200_000, 10, Advance: 500_000),
            new ImportRowDto("Санжар", 5_200_000, 173_333, 2.5m, BranchName: "Ombor"),
        ]));
        var sardor = await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Сардор", CalcMode: CalcMode.Schedule, MonthlySalary: 8_000_000));
        _sardor = sardor.Id;
        var daytime = (await _admin.GetAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules)).First(s => s.Kind == ScheduleKind.Weekly);
        await _admin.PutAsync<EmployeeV2Dto>(ApiV2.Routes.EmployeeSchedule(_sardor), new AssignScheduleRequest(daytime.Id, new DateOnly(2026, 10, 1)));
        await EventAsync(AttendanceType.In, 5, 8, 20); // 20 daq kech
        await EventAsync(AttendanceType.Out, 5, 17, 0);
        await _admin.PutAsync<object>(ApiV2.Routes.EmployeeDay(_sardor, new DateOnly(2026, 10, 6)), new DayOverrideRequest(DayOverrideKind.Excused, Paid: false, Note: "o'z hisobidan"));
        await _admin.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234-5678"));
    }

    public async Task DisposeAsync()
    {
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
    }

    private Task EventAsync(AttendanceType type, int day, int hour, int minute) =>
        _admin.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(_sardor, type, new DateTimeOffset(2026, 10, day, hour, minute, 0, Uz), "qo'lda"));

    private async Task<OylikApi> ApiAsync(string login, string password, string device)
    {
        var settings = ServerSettings.Create(null, "https://oylik.example", _apiKey, Guid.NewGuid(), deviceName: device);
        var api = new OylikApi(settings, _server.Clock, _ => _server.CreateClient(), _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        await api.LoginAsync(login, password);
        return api;
    }

    private async Task<PayrollPageViewModel> PageAsync(OylikApi? api = null, UserRole role = UserRole.Admin)
    {
        var page = new PayrollPageViewModel(api ?? _admin, role, () => _dialogs);
        page.PdfViewer = (title, slips, sheet, file) =>
        {
            _shown.Add((title, slips, sheet, file));
            return Task.CompletedTask;
        };
        await page.LoadAsync();
        page.Error.Should().BeNull();
        return page;
    }

    [AvaloniaFact]
    public async Task Schedule_payslip_has_terms_days_and_exact_rate()
    {
        var page = await PageAsync();
        var row = page.Rows.Single(r => r.Line.FullName == "Сардор");
        await page.ShowPayslipCommand.ExecuteAsync(row);
        page.Error.Should().BeNull();

        var (title, slips, sheet, file) = _shown.Single();
        sheet.Should().BeNull();
        title.Should().Be($"{Strings.Payslip} · Сардор");
        var m = slips.Single();
        file.Should().Be(Strings.PdfFileName(new MonthKey(2026, 10), "Сардор", m.TabelNo));
        m.TabelNo.Should().BeGreaterThan(0);
        m.Should().Match<PayslipModel>(x => x.Mode == PayMode.Schedule && x.Company == "Korxona" && !x.IsFinal && x.Month == new MonthKey(2026, 10)
                                            && x.MonthlySalary == 8_000_000 && x.Total == row.Line.Total && x.BasePay + x.OvertimePay == x.Total);
        m.ScheduleName.Should().NotBeNullOrEmpty();
        m.PlannedDays.Should().Be(27, "oktyabr: Du–Sh ish kunlari");
        m.HourlyRate.Should().Be(8_000_000m / m.PlannedMinutes * 60, "aniq stavka (yaxlitlanmagan) — formula izohi uchun");
        m.LateMinutes.Should().Be(20);
        m.Days.Single(d => d.Date.Day == 5).Should().Match<PayslipDay>(d => d.WorkedMinutes == 460 && d.LateMinutes == 20 && d.IsCorrected && d.Pay > 0
                                                                             && d.In == new DateTimeOffset(2026, 10, 5, 8, 20, 0, Uz));
        m.Days.Single(d => d.Date.Day == 6).Should().Match<PayslipDay>(d => d.Excused == ExcusedKind.Unpaid && d.Note!.Contains("o'z hisobidan"));
        m.Days.Sum(d => d.Pay).Should().Be(m.BasePay, "Σ kunlik = asosiy to'lov (5.11)");
    }

    [AvaloniaFact]
    public async Task Daily_payslip_carries_advances_and_days_in_month()
    {
        var settings = await _admin.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
        await _admin.PutAsync<SettingsDto>(ApiV2.Routes.Settings, new UpdateSettingsRequest(DaysInMonth: 26, RowVersion: settings.RowVersion)); // PDF «stavka = oklad / 26»
        var page = await PageAsync();
        await page.ShowPayslipCommand.ExecuteAsync(page.Rows.Single(r => r.Line.FullName == "Олим ака"));
        var m = _shown.Single().Slips.Single();
        m.Should().Match<PayslipModel>(x => x.Mode == PayMode.Daily && x.DailyRate == 200_000 && x.DaysWorked == 10 && x.DaysInMonth == 26
                                            && x.Total == 2_000_000 && x.AdvanceTotal == 500_000 && x.Remainder == 1_500_000 && x.ScheduleName == null);
        m.Advances.Should().ContainSingle().Which.Should().Match<PayslipAdvance>(a => a.Amount == 500_000 && a.Kind == AdvanceKind.Cash);
    }

    [AvaloniaFact]
    public async Task Sheet_follows_branch_filter_and_rahbar_can_open_it()
    {
        var rahbar = await ApiAsync("rahbar", "1234-5678", "rahbar-pc");
        var page = await PageAsync(rahbar, UserRole.Rahbar);
        await page.ShowSheetCommand.ExecuteAsync(null);
        var all = _shown.Single();
        all.Title.Should().Be(Strings.PayrollSheet);
        all.File.Should().Be(Strings.PdfSheetFileName(new MonthKey(2026, 10), null));
        all.Sheet!.Rows.Select(r => (r.No, r.Name)).Should().Equal((1, "Олим ака"), (2, "Санжар"), (3, "Сардор"));
        all.Sheet.Total.Should().Be(page.Rows.Sum(r => r.Line.Total));
        all.Sheet.Rows[1].Measure.Should().Be(Strings.PdfSheetMeasureV2(new PaySheetRowDto(Guid.Empty, "", null, null, CalcMode.Daily, 0, 0, null, 2.5m, 0, 0, 0, 0, 0, [], [])));

        page.Branch = page.BranchOptions.Single(b => b.Name == "Ombor");
        await page.ShowSheetCommand.ExecuteAsync(null);
        var ombor = _shown[1];
        ombor.Sheet!.Branch.Should().Be("Ombor");
        ombor.Sheet.Rows.Select(r => r.Name).Should().Equal("Санжар");
        ombor.File.Should().Be(Strings.PdfSheetFileName(new MonthKey(2026, 10), "Ombor"));
    }

    [AvaloniaTheory]
    [InlineData(UiLanguage.UzLatn)]
    [InlineData(UiLanguage.UzCyrl)]
    [InlineData(UiLanguage.Ru)]
    public async Task Pdf_renders_payslips_and_sheet_in_every_language(UiLanguage language)
    {
        var before = Strings.Language;
        Strings.SetLanguage(language);
        try
        {
            var page = await PageAsync();
            foreach (var row in page.Rows.ToList())
                await page.ShowPayslipCommand.ExecuteAsync(row);
            await page.ShowSheetCommand.ExecuteAsync(null);
            var slips = _shown.SelectMany(s => s.Slips).ToList();
            slips.Should().HaveCount(3);
            var pdf = PayslipPdf.Pdf(slips, _shown.Last().Sheet);
            pdf.Take(4).Should().Equal("%PDF"u8.ToArray());
            pdf.Length.Should().BeGreaterThan(10_000);
        }
        finally
        {
            Strings.SetLanguage(before);
        }
    }
}
