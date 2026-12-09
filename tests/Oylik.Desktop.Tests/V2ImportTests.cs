using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;
using ClientExcel = Oylik.Client.Excel;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.Tests;

/// <summary>B2.6 (a) / TZ 5.7: Excel import v2 — fayl klientda o'qiladi, server ism bo'yicha bog'laydi; «faqat xodimlar» va «oy sifatida».</summary>
public sealed class V2ImportTests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly ScriptedDialogs _dialogs = new();
    private string _apiKey = "";
    private string _password = "";
    private OylikApi _admin = null!;

    internal static string Sample([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "docs", "sample.xlsx"));

    public async Task InitializeAsync()
    {
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _admin = await ApiAsync("admin", _password, "admin-pc");
        await _admin.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234-5678"));
    }

    public async Task DisposeAsync()
    {
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
    }

    private async Task<OylikApi> ApiAsync(string login, string password, string device)
    {
        var settings = ServerSettings.Create(null, "https://oylik.example", _apiKey, Guid.NewGuid(), deviceName: device);
        var api = new OylikApi(settings, _server.Clock, _ => _server.CreateClient(), _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        await api.LoginAsync(login, password);
        return api;
    }

    private async Task<V2ImportViewModel> DialogAsync(MonthKey? start = null)
    {
        var vm = new V2ImportViewModel(_admin, () => _dialogs, start);
        await vm.LoadAsync();
        vm.Error.Should().BeNull();
        return vm;
    }

    [Fact]
    public void Client_importer_reads_the_sample_like_the_legacy_one()
    {
        var client = ClientExcel.ExcelImporter.Read(Sample(), 30);
        var legacy = Legacy.ExcelImporter.Read(Sample(), 30);
        client.Rows.Should().HaveCount(legacy.Rows.Count).And.HaveCountGreaterThan(50);
        client.Rows.Select(r => (r.RowNumber, r.FullName, r.MonthlySalary, r.DailyRate, r.DailyRateIsManual, r.DaysWorked, r.Advance, r.Warnings.Count))
            .Should().Equal(legacy.Rows.Select(r => (r.RowNumber, r.FullName, r.MonthlySalary, r.DailyRate, r.DailyRateIsManual, r.DaysWorked, r.Advance, r.Warnings.Count)));
        (client.SheetName, client.SkippedEmpty, client.Errors.Count).Should().Be((legacy.SheetName, legacy.SkippedEmpty, legacy.Errors.Count));
        Enum.GetNames<ClientExcel.ImportIssueKind>().Should().Equal(Enum.GetNames<Legacy.ImportIssueKind>(), "matn xaritasi tartib bo'yicha");
    }

    [AvaloniaFact]
    public async Task As_period_creates_the_month_and_the_payroll_page_opens_it()
    {
        await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("  сардор "));
        var legacy = ClientExcel.ExcelImporter.Read(Sample(), 30);

        await _admin.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 9, [new ImportRowDto("Синов Ишчи", 3_000_000, 100_000, 2)]));
        var september = (await _admin.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single();
        await _admin.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(september.Id), new ClosePeriodRequest(Force: true));

        var page = new PayrollPageViewModel(_admin, UserRole.Admin, () => _dialogs);
        await page.LoadAsync();
        page.Key.Should().Be(new MonthKey(2026, 9), "sahifa boshqa (yopiq) oyda");
        V2ImportViewModel? seen = null;
        page.ImportEditor = async vm =>
        {
            seen = vm;
            vm.SelectedMonth!.Key.Should().Be(new MonthKey(2026, 9), "sahifadagi oy");
            vm.SelectedMonth = vm.MonthOptions.Single(m => m.Key == new MonthKey(2026, 10));
            _dialogs.OpenExcel = Sample();
            await vm.ChooseFileCommand.ExecuteAsync(null);
            vm.HasPreview.Should().BeTrue();
            vm.Rows.Should().HaveCount(legacy.Rows.Count);
            vm.Summary.Should().Be(Strings.ImportSummary(legacy.Rows.Count, legacy.Rows.Count - 1, 1, 0, legacy.SkippedEmpty), "«Сардор» — bog'lanadi");
            vm.ImportButtonText.Should().Be(Strings.ImportButton(Strings.Month(new MonthKey(2026, 10)), legacy.Rows.Count));
            await vm.ImportAsync();
            vm.Error.Should().BeNull();
        };
        await page.ImportExcelCommand.ExecuteAsync(null);

        seen!.Result.Should().Match<ImportResponse>(r => r.EmployeesCreated == legacy.Rows.Count - 1 && r.LinesWritten == legacy.Rows.Count);
        seen.ImportedPeriod.Should().Be(new MonthKey(2026, 10));
        _dialogs.Messages.Should().Contain(Strings.ImportDoneV2(seen.Result!));
        page.Key.Should().Be(new MonthKey(2026, 10));
        page.Rows.Should().HaveCount(legacy.Rows.Count);
    }

    /// <summary>
    /// B4 (2d, TZ 5.7): ko'rib chiqishda har qatorning holati — yangi / mavjud / mavjud (nofaol) / takror (faylda yoki bazada noaniq);
    /// o'tgan oy (sentyabr; joriy — oktabr) importi mavjud xodim kartasini o'zgartirmaydi (R9.3; joriy oy importi — ImportMatchV2Tests),
    /// takror qatorlar server tomonidan o'tkaziladi.
    /// </summary>
    [AvaloniaFact]
    public async Task Preview_shows_name_matching_and_month_import_keeps_existing_cards()
    {
        var legacy = ClientExcel.ExcelImporter.Read(Sample(), 30);
        string[] taken = ["Сардор", "Тимур (бух)", "Олим ака (тест)"]; // bazada bor bo'ladigan ismlar
        var first = legacy.Rows.First(r => !taken.Contains(r.FullName));
        var last = legacy.Rows.Last(r => !taken.Contains(r.FullName));
        var file = Path.Combine(Path.GetTempPath(), $"oylik-import-{Guid.NewGuid():N}.xlsx");
        using (var book = new ClosedXML.Excel.XLWorkbook(Sample()))
        {
            book.Worksheet(legacy.SheetName).Cell(last.RowNumber, 3).Value = first.FullName.ToUpperInvariant(); // faylda takror
            book.SaveAs(file);
        }
        try
        {
            var sardor = await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Сардор", MonthlySalary: 9_000_000));
            var timur = await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Тимур (бух)"));
            await _admin.PatchAsync<EmployeeV2Dto>(ApiV2.Routes.Employee(timur.Id), new UpdateEmployeeRequest(IsActive: false, RowVersion: timur.RowVersion));
            foreach (var _ in new[] { 1, 2 })
                await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Олим ака (тест)"));

            var vm = await DialogAsync(new MonthKey(2026, 9)); // R9.3: o'tgan oy (soat 12.10) — karta o'zgarmaydi
            vm.LinkNote.Should().Be(Strings.ImportLinkNotePeriod);
            vm.AsPeriod = false;
            vm.LinkNote.Should().Be(Strings.ImportLinkNoteEmployees);
            vm.AsPeriod = true;
            vm.ReadFile(file);

            var match = vm.Rows.ToDictionary(r => r.Row.RowNumber, r => r.Match);
            vm.Rows.Single(r => r.Row.FullName == "Сардор").Match.Should().Be(ImportMatch.Linked);
            vm.Rows.Single(r => r.Row.FullName == "Тимур (бух)").Match.Should().Be(ImportMatch.LinkedInactive);
            vm.Rows.Single(r => r.Row.FullName == "Олим ака (тест)").Match.Should().Be(ImportMatch.Duplicate, "bazada ikkita faol");
            match[first.RowNumber].Should().Be(ImportMatch.New);
            match[last.RowNumber].Should().Be(ImportMatch.Duplicate, "faylda ikkinchi marta");
            vm.Rows.Single(r => r.Row.RowNumber == last.RowNumber).MatchText.Should().Be(Strings.ImportMatchDuplicate);
            vm.Rows.Count(r => r.Match == ImportMatch.New).Should().Be(legacy.Rows.Count - 4);
            vm.Summary.Should().Be(Strings.ImportSummary(legacy.Rows.Count, legacy.Rows.Count - 4, 2, 2, legacy.SkippedEmpty));
            vm.Messages.Should().Contain(Strings.ImportAmbiguousName("Олим ака (тест)", 2))
                .And.Contain(Strings.ImportDuplicateInFile(first.FullName.ToUpperInvariant()));

            await vm.ImportAsync();
            vm.Error.Should().BeNull();
            vm.Result.Should().Match<ImportResponse>(r => r.EmployeesCreated == legacy.Rows.Count - 4 && r.EmployeesUpdated == 0
                && r.LinesWritten == legacy.Rows.Count - 2 && r.Skipped == 2, "takror qatorlar — server ham o'tkazadi");
            var cards = await _admin.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true");
            cards.Single(e => e.Id == sardor.Id).MonthlySalary.Should().Be(9_000_000, "o'tgan oy importi kartani o'zgartirmaydi (R9.3)");
            var period = (await _admin.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single();
            var page = await _admin.GetAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id));
            page.Lines.Single(l => l.EmployeeId == sardor.Id).MonthlySalary.Should().Be(legacy.Rows.Single(r => r.FullName == "Сардор").MonthlySalary);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// X: ko'rib chiqish server bilan bir kalit (NameMatch) — kirill «ВАЛИЕВ АЛИ» lotin «Valiyev Ali»ga bog'lanadi; q/k farqi — yangi;
    /// bitta kalitga ikki xodim (so'z tartibi farqli) — takror/noaniq, ogohlantirish, server ham yaratmaydi. Xulosa «Yangi yaratiladi: N».
    /// </summary>
    [AvaloniaFact]
    public async Task Preview_matches_names_with_the_server_key()
    {
        var legacy = ClientExcel.ExcelImporter.Read(Sample(), 30);
        var rows = legacy.Rows.Take(3).ToList();
        var file = Path.Combine(Path.GetTempPath(), $"oylik-import-{Guid.NewGuid():N}.xlsx");
        using (var book = new ClosedXML.Excel.XLWorkbook(Sample()))
        {
            var sheet = book.Worksheet(legacy.SheetName);
            sheet.Cell(rows[0].RowNumber, 3).Value = "ВАЛИЕВ АЛИ";
            sheet.Cell(rows[1].RowNumber, 3).Value = "Kodirov Sinov";
            sheet.Cell(rows[2].RowNumber, 3).Value = "Синов Икки";
            book.SaveAs(file);
        }
        try
        {
            var vali = await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Valiyev Ali"));
            foreach (var name in new[] { "Qodirov Sinov", "Sinov Ikki", "Ikki Sinov" })
                await _admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest(name));

            var vm = await DialogAsync(new MonthKey(2026, 10));
            vm.ReadFile(file);
            vm.Rows.Single(r => r.Row.FullName == "ВАЛИЕВ АЛИ").Match.Should().Be(ImportMatch.Linked);
            vm.Rows.Single(r => r.Row.FullName == "Kodirov Sinov").Match.Should().Be(ImportMatch.New, "q/k — boshqa ism");
            vm.Rows.Single(r => r.Row.FullName == "Синов Икки").Match.Should().Be(ImportMatch.Duplicate, "ikki xodimga mos");
            vm.Messages.Should().Contain(Strings.ImportAmbiguousName("Синов Икки", 2));
            vm.Summary.Should().Be(Strings.ImportSummary(legacy.Rows.Count, legacy.Rows.Count - 2, 1, 1, legacy.SkippedEmpty))
                .And.Contain($"Yangi yaratiladi: {legacy.Rows.Count - 2}");

            await vm.ImportAsync();
            vm.Error.Should().BeNull();
            vm.Result.Should().Match<ImportResponse>(r => r.EmployeesCreated == legacy.Rows.Count - 2 && r.Skipped == 1, "server — xuddi ko'rib chiqishdagidek");
            var cards = await _admin.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true");
            cards.Should().NotContain(e => e.FullName == "ВАЛИЕВ АЛИ" || e.FullName == "Синов Икки");
            var period = (await _admin.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single();
            (await _admin.GetAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id))).Lines.Should().Contain(l => l.EmployeeId == vali.Id);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// B4 (3a): import bajarildi, javob yo'qoldi — qayta bosish o'sha RequestId bilan: server avvalgi natijani qaytaradi, qayta bajarmaydi
    /// (avans ikki marta qo'shilmaydi). Javobsiz urinishdan keyin boshqa oy tanlansa — ID_CONFLICT matni. Yangi fayl — yangi RequestId.
    /// </summary>
    [AvaloniaFact]
    public async Task Lost_import_response_is_retried_with_the_same_request_id_and_runs_once()
    {
        var lossy = new LostResponseApi(_admin);
        var vm = new V2ImportViewModel(lossy, () => _dialogs, new MonthKey(2026, 10));
        await vm.LoadAsync();
        vm.ReadFile(Sample());
        Guid IdOf(int i) => ((ImportRequest)lossy.Posts[i].Body!).RequestId ?? Guid.Empty;

        lossy.LoseNext = path => path == ApiV2.Routes.Import;
        await vm.ImportAsync();
        vm.Result.Should().BeNull("javob kelmadi");
        vm.Error.Should().Be(Strings.ImportResultUnknown);
        await vm.ImportAsync(); // qayta bosish
        vm.Error.Should().BeNull();
        vm.Result!.EmployeesCreated.Should().Be(vm.Rows.Count, "avvalgi (birinchi) natija — qayta bajarilganda 0 bo'lardi");
        IdOf(0).Should().NotBeEmpty().And.Be(IdOf(1));
        (await _admin.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees)).Should().HaveCount(vm.Rows.Count);

        // Yangi fayl — yangi kalit; javobsiz urinishdan keyin «faqat xodimlar»ga o'tildi — o'sha kalit, boshqa mazmun
        vm.ReadFile(Sample());
        lossy.LoseNext = path => path == ApiV2.Routes.Import;
        await vm.ImportAsync();
        IdOf(2).Should().NotBe(IdOf(0));
        vm.AsPeriod = false;
        await vm.ImportAsync();
        vm.Error.Should().Be(Strings.ImportIdConflict);
        IdOf(3).Should().Be(IdOf(2));
    }

    [AvaloniaFact]
    public async Task Employees_only_writes_cards_without_a_month()
    {
        var vm = await DialogAsync(new MonthKey(2026, 10));
        vm.AsPeriod = false;
        vm.ReadFile(Sample());
        vm.ImportButtonText.Should().Be(Strings.ImportButton(null, vm.Rows.Count));
        await vm.ImportAsync();
        vm.Error.Should().BeNull();
        vm.ImportedPeriod.Should().BeNull();
        vm.Result!.LinesWritten.Should().Be(0);
        (await _admin.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().BeEmpty();
        (await _admin.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees)).Should().HaveCount(vm.Rows.Count);
    }

    [AvaloniaFact]
    public async Task Closed_month_and_another_open_month_are_refused_before_sending()
    {
        await _admin.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 9, [new ImportRowDto("Нодир", 3_000_000, 100_000, 2)]));
        var september = (await _admin.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single();
        await _admin.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(september.Id), new ClosePeriodRequest(Force: true));
        await _admin.PostAsync<PeriodDto>(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10));

        var vm = await DialogAsync();
        vm.SelectedMonth!.Key.Should().Be(new MonthKey(2026, 11), "oy berilmasa — oxirgisidan keyingi");
        vm.ReadFile(Sample());

        vm.SelectedMonth = vm.MonthOptions.Single(m => m.Key == new MonthKey(2026, 9));
        await vm.ImportAsync();
        vm.Error.Should().Be(Strings.ImportPeriodClosed(Strings.Month(new MonthKey(2026, 9))));

        vm.SelectedMonth = vm.MonthOptions.Single(m => m.Key == new MonthKey(2026, 11));
        await vm.ImportAsync();
        vm.Error.Should().Be(Strings.OpenPeriodFirst(new MonthKey(2026, 10)), "R5: oktyabr ochiq");
        vm.Result.Should().BeNull();
        (await _admin.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().HaveCount(2);

        vm.SelectedMonth = vm.MonthOptions.Single(m => m.Key == new MonthKey(2026, 10));
        await vm.ImportAsync();
        vm.Error.Should().BeNull();
        vm.Result!.LinesWritten.Should().Be(vm.Rows.Count);
    }

    [AvaloniaFact]
    public async Task Unreadable_file_shows_error_and_rahbar_has_no_import()
    {
        var vm = await DialogAsync();
        var bad = Path.Combine(Path.GetTempPath(), $"oylik-bad-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(bad, "emas");
        try
        {
            vm.ReadFile(bad);
        }
        finally
        {
            File.Delete(bad);
        }
        vm.HasPreview.Should().BeFalse();
        vm.Error.Should().StartWith(Strings.ReadFileFailed("").TrimEnd());
        await vm.ImportAsync();
        vm.Result.Should().BeNull();

        var rahbar = await ApiAsync("rahbar", "1234-5678", "rahbar-pc");
        var page = new PayrollPageViewModel(rahbar, UserRole.Rahbar, () => _dialogs);
        await page.LoadAsync();
        page.CanEdit.Should().BeFalse();
        var called = false;
        page.ImportEditor = _ =>
        {
            called = true;
            return Task.CompletedTask;
        };
        await page.ImportExcelCommand.ExecuteAsync(null);
        called.Should().BeFalse();
    }
}

/// <summary>B2.6: import oynasi 3 tilda — ko'rib chiqishda matnlar kesilmaydi.</summary>
public sealed class V2ImportLayoutTests : IDisposable
{
    private Window? _window;

    public void Dispose()
    {
        _window?.Close();
        Strings.SetLanguage(UiLanguage.UzLatn);
    }

    [AvaloniaTheory]
    [InlineData("uz-Latn")]
    [InlineData("uz-Cyrl")]
    [InlineData("ru")]
    public async Task Preview_texts_fit(string lang)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        var vm = new V2ImportViewModel(new FakeServer(), () => null, new MonthKey(2026, 9));
        await vm.LoadAsync();
        vm.ReadFile(V2ImportTests.Sample());
        vm.HasPreview.Should().BeTrue();
        vm.Rows.Select(r => r.Match).Distinct().Should().HaveCount(Enum.GetValues<ImportMatch>().Length, "har holat matni ko'rinadi (B4 2d)");
        // Har holatli qator ekranda (virtualizatsiya) — birinchi qatorlar shu holatlarda
        var shown = vm.Rows.GroupBy(r => r.Match).Select(g => g.First()).ToList();
        foreach (var row in shown)
            vm.Rows.Move(vm.Rows.IndexOf(row), 0);
        vm.SelectedMonth = vm.MonthOptions.Single(m => m.Key == new MonthKey(2026, 9)); // eng uzun oy nomi

        _window = new V2ImportWindow { DataContext = vm };
        _window.Show();
        for (var i = 0; i < 3; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
        }

        var checkedBlocks = 0;
        foreach (var tb in _window.GetVisualDescendants().OfType<TextBlock>()
                     .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.TextWrapping == Avalonia.Media.TextWrapping.NoWrap
                                 && t.TextTrimming == Avalonia.Media.TextTrimming.None))
        {
            if (tb.FindAncestorOfType<TextBox>() is not null)
                continue;
            Measure.TextWidth(tb.Text!, tb.FontSize, tb.FontWeight)
                .Should().BeLessThanOrEqualTo(tb.Bounds.Width - tb.Padding.Left - tb.Padding.Right + 0.5, $"{lang}: «{tb.Text}»");
            var button = tb.FindAncestorOfType<Button>();
            if (button is not null)
                tb.TranslatePoint(new Point(tb.Bounds.Width, 0), button)!.Value.X.Should().BeLessThanOrEqualTo(button.Bounds.Width + 0.5, $"{lang}: «{tb.Text}» tugmada");
            checkedBlocks++;
        }
        checkedBlocks.Should().BeGreaterThan(8);
    }

    /// <summary>Soxta server: 30 kun, oy yo'q; xodimlar — har moslash holati bo'lsin (mavjud, nofaol, bazada ikki faol — takror).</summary>
    private sealed class FakeServer : IOylikApi
    {
        private static EmployeeV2Dto Employee(string name, bool active) =>
            new(Guid.NewGuid(), name, null, null, active, null, CalcMode.Daily, 0, 0, null, null, false, false, DateTimeOffset.UnixEpoch, "v");

        public UserSession? Session => null;
        public ApiState State => ApiState.Online;
        public event Action? SessionExpired { add { } remove { } }
        public event Action<ApiState>? StateChanged { add { } remove { } }
        public event Action<Contracts.SyncNudge>? Nudged { add { } remove { } }
        public event Action<Client.Connection.RealtimeState>? RealtimeChanged { add { } remove { } }

        public Task<T> GetAsync<T>(string path, CancellationToken ct = default)
        {
            object result = path switch
            {
                ApiV2.Routes.Settings => new SettingsDto("Demo", 30, 8, true, new SettingsPolicyDto(10, OvertimeMode.None), "v"),
                ApiV2.Routes.Periods => new List<PeriodDto>(),
                _ when path.StartsWith(ApiV2.Routes.Employees, StringComparison.Ordinal) => new List<EmployeeV2Dto>
                {
                    Employee("Сардор", true), Employee("Тимур (бух)", false), Employee("Олим ака (тест)", true), Employee("Олим ака (тест)", true),
                },
                _ => throw new InvalidOperationException(path),
            };
            return Task.FromResult((T)result);
        }

        public Task<Contracts.HealthResponse> CheckAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<UserSession> LoginAsync(string login, string password, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<T> PostAsync<T>(string path, object? body, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PostAsync(string path, object? body, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<T> PutAsync<T>(string path, object? body, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<T> PatchAsync<T>(string path, object? body, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]?> GetBytesAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PutBytesAsync(string path, byte[] content, string contentType, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
