using Avalonia.Headless.XUnit;
using ClosedXML.Excel;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;
using ClientExcel = Oylik.Client.Excel;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.Tests;

/// <summary>B2.6 (b) / TZ 5.8: Excel eksport v2 — ExportDto serverdan, fayl klientda: 8 ustun, real formulalar, JAMI, jadvalli qator (H13.9), tarmoq filtri.</summary>
public sealed class V2ExportTests : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly ScriptedDialogs _dialogs = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oylik-export-" + Guid.NewGuid().ToString("N"));
    private string _apiKey = "";
    private string _password = "";
    private OylikApi _admin = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _admin = await ApiAsync("admin", _password, "admin-pc");
        await _admin.PostAsync<BranchDto>(ApiV2.Routes.Branches, new CreateBranchRequest("Ombor"));
        await _admin.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Олим ака", 6_000_000, 200_000, 10, Advance: 500_000),
            new ImportRowDto("Санжар", 5_200_000, 173_333, 2.5m, BranchName: "Ombor"),
        ]));
        // Jadvalli xodim (H13.9): Du–Sh 08:00–17:00, 5-oktabr — 9 soat (tanaffus bilan 8:00)
        var sardor = await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Сардор", CalcMode: CalcMode.Schedule, MonthlySalary: 8_000_000));
        var daytime = (await _admin.GetAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules)).First(s => s.Kind == ScheduleKind.Weekly);
        await _admin.PutAsync<EmployeeV2Dto>(ApiV2.Routes.EmployeeSchedule(sardor.Id), new AssignScheduleRequest(daytime.Id, new DateOnly(2026, 10, 1)));
        await _admin.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(sardor.Id, AttendanceType.In, new DateTimeOffset(2026, 10, 5, 8, 0, 0, Uz), "qo'lda"));
        await _admin.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(sardor.Id, AttendanceType.Out, new DateTimeOffset(2026, 10, 5, 17, 0, 0, Uz), "qo'lda"));
        await _admin.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234"));
    }

    public async Task DisposeAsync()
    {
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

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
        await page.LoadAsync();
        page.Error.Should().BeNull();
        return page;
    }

    [AvaloniaFact]
    public async Task Workbook_has_template_columns_real_formulas_and_a_schedule_row()
    {
        var page = await PageAsync();
        var path = _dialogs.SaveExcel = Path.Combine(_dir, "oktyabr.xlsx");
        await page.ExportExcelCommand.ExecuteAsync(null);
        page.Error.Should().BeNull();
        page.Info.Should().Be(Strings.Exported("oktyabr.xlsx"));
        _dialogs.SaveExcelNames.Should().Equal("Oylik_2026-10.xlsx");

        var lines = page.Rows.Select(r => r.Line).ToList();
        using var book = new XLWorkbook(path);
        var ws = book.Worksheet("Лист1");
        Enumerable.Range(1, 8).Select(c => ws.Cell(1, c).GetString()).Should().Equal(ClientExcel.ExcelExporter.Headers);
        Enumerable.Range(2, 3).Select(r => ws.Cell(r, 3).GetString()).Should().Equal("Олим ака", "Санжар", "Сардор");

        ws.Cell("F2").FormulaA1.Should().Be("E2*D2");
        ws.Cell("H2").FormulaA1.Should().Be("F2-G2");
        ws.Cell("F2").Value.GetNumber().Should().Be(2_000_000);
        ws.Cell("H2").Value.GetNumber().Should().Be(1_500_000);
        ws.Cell("E3").Value.GetNumber().Should().Be(2.5);
        ws.Cell("F2").Style.NumberFormat.Format.Should().Be("#,##0");

        // H13.9: jadvalli — Сумма/Кун bo'sh, Жами qiymat + izoh
        var sardor = lines.Single(l => l.FullName == "Сардор");
        sardor.Total.Should().BeGreaterThan(0);
        ws.Cell("D4").IsEmpty().Should().BeTrue();
        ws.Cell("E4").IsEmpty().Should().BeTrue();
        ws.Cell("F4").HasFormula.Should().BeFalse();
        ws.Cell("F4").Value.GetNumber().Should().Be(sardor.Total);
        ws.Cell("F4").GetComment().Text.Should().Contain(Strings.HoursMinutes(480), "9 soat − 60 daq tanaffus");

        ws.Cell("C5").GetString().Should().Be("JAMI");
        ws.Cell("F5").FormulaA1.Should().Be("SUM(F2:F4)");
        // Real formula: E×D yaxlitlanmaydi (2,5 × 173 333 = 433 332,5; dastur 433 333) — eski eksport kabi, «#,##0» ko'rinishda bir xil
        ws.Cell("F5").Value.GetNumber().Should().Be(lines.Sum(l => l.Total) - 0.5);
        ws.Cell("H5").Value.GetNumber().Should().Be(lines.Sum(l => l.Remainder) - 0.5);
        ws.SheetView.SplitRow.Should().Be(1);
    }

    [AvaloniaFact]
    public async Task Branch_filter_limits_rows_and_names_the_file()
    {
        var page = await PageAsync();
        page.Branch = page.BranchOptions.Single(b => b.Name == "Ombor");
        var path = _dialogs.SaveExcel = Path.Combine(_dir, "ombor.xlsx");
        await page.ExportExcelCommand.ExecuteAsync(null);
        _dialogs.SaveExcelNames.Should().Equal("Oylik_2026-10 - Ombor.xlsx");
        using var book = new XLWorkbook(path);
        var ws = book.Worksheet(1);
        ws.Cell("C2").GetString().Should().Be("Санжар");
        ws.Cell("C3").GetString().Should().Be("JAMI");
        ws.Cell("F3").Value.GetNumber().Should().Be(433_332.5, "real formula 2,5 × 173 333 (eski eksport kabi, yaxlitlanmaydi)");
    }

    [AvaloniaFact]
    public async Task Rahbar_exports_cancel_writes_nothing_and_locked_file_shows_error()
    {
        var rahbar = await ApiAsync("rahbar", "1234", "rahbar-pc");
        var page = await PageAsync(rahbar, UserRole.Rahbar);

        _dialogs.SaveExcel = null;
        await page.ExportExcelCommand.ExecuteAsync(null);
        (page.Info, page.Error).Should().Be((null, null));
        Directory.EnumerateFiles(_dir).Should().BeEmpty();

        var path = _dialogs.SaveExcel = Path.Combine(_dir, "rahbar.xlsx");
        await page.ExportExcelCommand.ExecuteAsync(null);
        File.Exists(path).Should().BeTrue("Rahbar ham eksport qiladi (o'quvchi)");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await page.ExportExcelCommand.ExecuteAsync(null);
            page.Error.Should().StartWith(Strings.ExportFailed("").TrimEnd());
        }
    }
}
