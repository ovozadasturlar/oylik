using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;
using EmployeeFilter = Oylik.Desktop.ViewModels.EmployeeFilter;

namespace Oylik.Desktop.Tests;

/// <summary>B2.2: Xodimlar ekrani serverga qarshi (TestServer, haqiqiy v2 API).</summary>
public sealed class V2EmployeesTests : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly ScriptedDialogs _dialogs = new();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "oylik-v2emp-" + Guid.NewGuid().ToString("N"));
    private string _apiKey = "";
    private string _password = "";
    private OylikApi _other = null!;
    private Guid _periodId;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_temp);
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _other = await ApiAsync("admin", _password, "other-pc");
        await _other.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Олим ака", 6_000_000, 230_769, 10),
            new ImportRowDto("Санжар", 5_200_000, 200_000, 0),
        ]));
        _periodId = (await _other.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single().Id;
        await _other.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234-5678"));
    }

    public async Task DisposeAsync()
    {
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    private async Task<OylikApi> ApiAsync(string login, string password, string device)
    {
        var settings = ServerSettings.Create(null, "https://oylik.example", _apiKey, Guid.NewGuid(), deviceName: device);
        var api = new OylikApi(settings, _server.Clock, _ => _server.CreateClient(), _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        await api.LoginAsync(login, password);
        return api;
    }

    private async Task<EmployeesPageViewModel> PageAsync(string login = "admin", UserRole role = UserRole.Admin)
    {
        var api = await ApiAsync(login, login == "admin" ? _password : "1234-5678", "pc-" + login);
        var vm = new EmployeesPageViewModel(api, role, () => _dialogs, () => new DateOnly(2026, 10, 12));
        await vm.LoadAsync();
        return vm;
    }

    private async Task<EmployeeV2Dto> ServerEmployeeAsync(string name) =>
        (await _other.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true")).Single(e => e.FullName == name);

    private static EmployeeRow Row(EmployeesPageViewModel vm, string name) => vm.Rows.Single(r => r.Name == name);

    [AvaloniaFact]
    public async Task Lists_employees_with_counts_filter_and_search()
    {
        var vm = await PageAsync();
        vm.Error.Should().BeNull();
        vm.Rows.Select(r => r.Name).Should().Equal("Олим ака", "Санжар");
        vm.Rows.Should().OnlyContain(r => r.TabelNo.Length > 0, "tabel serverdan");
        vm.CountActive.Should().EndWith("2");
        vm.SearchText = "сан";
        vm.Rows.Select(r => r.Name).Should().Equal("Санжар");
    }

    [AvaloniaFact]
    public async Task Cell_edits_are_optimistic_and_reach_the_server()
    {
        var vm = await PageAsync();
        var row = Row(vm, "Санжар");
        row.NoteText = "Ombor";
        row.SalaryText = "7"; // qisqa: 7 000 000
        row.NameText = "Санжар ака";
        row.Line.FullName.Should().Be("Санжар ака", "optimistik");
        await vm.WhenSavedAsync();

        vm.Error.Should().BeNull();
        var server = await ServerEmployeeAsync("Санжар ака");
        (server.Note, server.MonthlySalary).Should().Be(("Ombor", 7_000_000L));
        row.Line.Should().Be(server);

        row.NameText = "  ";
        vm.Error.Should().Be(Strings.NameRequired);
        row.Line.FullName.Should().Be("Санжар ака");
    }

    [AvaloniaFact]
    public async Task Conflict_offers_the_current_value()
    {
        var vm = await PageAsync();
        var current = await ServerEmployeeAsync("Олим ака");
        await _other.PatchAsync<EmployeeV2Dto>(ApiV2.Routes.Employee(current.Id), new UpdateEmployeeRequest(Note: "boshqa", RowVersion: current.RowVersion));
        _dialogs.Choices.Enqueue(1); // meniki

        Row(vm, "Олим ака").SalaryText = "8000000";
        await vm.WhenSavedAsync();
        _dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Олим ака");
        var server = await ServerEmployeeAsync("Олим ака");
        (server.MonthlySalary, server.Note).Should().Be((8_000_000L, "boshqa"));
    }

    [AvaloniaFact]
    public async Task New_employee_gets_a_server_tabel_and_lands_in_the_open_month_seen_by_payroll_nudge()
    {
        var vm = await PageAsync();
        var payroll = new PayrollPageViewModel(await ApiAsync("admin", _password, "pc-2"), UserRole.Admin, () => _dialogs);
        await payroll.LoadAsync();
        payroll.Rows.Should().HaveCount(2);

        EmployeeRow? editing = null;
        vm.EditNameRequested += r => editing = r;
        await vm.NewEmployeeAsync();
        editing.Should().NotBeNull("Ism katagi tahrirga ochiladi");
        editing!.Name.Should().Be(Strings.NewEmployeeTitle);
        editing.TabelNo.Should().NotBeNullOrEmpty();
        vm.SelectedRow.Should().BeSameAs(editing);
        int.Parse(editing.TabelNo).Should().BeGreaterThan(vm.Rows.Where(r => r != editing).Max(r => int.Parse(r.TabelNo)));

        await payroll.OnNudge(new SyncNudge(SyncTopic.Employees));
        payroll.Rows.Should().Contain(r => r.EmployeeId == editing.Id, "yangi xodim ochiq oyga darhol tushadi (server)");
    }

    [AvaloniaFact]
    public async Task Server_nudge_reaches_payroll_through_realtime()
    {
        var api = await ApiAsync("admin", _password, "pc-rt");
        var payroll = new PayrollPageViewModel(api, UserRole.Admin, () => _dialogs);
        await payroll.LoadAsync();
        var nudged = new TaskCompletionSource<SyncNudge>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Nudged += n => { if (n.Topic == SyncTopic.Employees) nudged.TrySetResult(n); };
        await WaitAsync(() => api.RealtimeState == RealtimeState.Connected);

        await _other.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Сардор"));
        var nudge = await nudged.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await payroll.OnNudge(nudge);
        payroll.Rows.Should().Contain(r => r.Name == "Сардор");
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 150 && !condition(); i++)
            await Task.Delay(100);
        condition().Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task Employee_without_history_is_deleted_with_history_is_offered_to_make_inactive()
    {
        await _other.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Бекзод"));
        var vm = await PageAsync();
        _dialogs.Confirm = true;
        await vm.DeleteAsync(Row(vm, "Бекзод"));
        vm.Rows.Should().NotContain(r => r.Name == "Бекзод");
        (await _other.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true")).Should().NotContain(e => e.FullName == "Бекзод");

        // Олим ака — oylikda 10 kun (tarix) → «Nofaol qilish» taklifi
        var olim = Row(vm, "Олим ака");
        olim.CanDelete.Should().BeFalse("oylikda kunlari bor — tarix");
        _dialogs.Messages.Clear();
        _dialogs.Choices.Enqueue(0); // «Nofaol qilish»
        await vm.DeleteAsync(olim);
        await vm.WhenSavedAsync();
        _dialogs.Messages.Should().ContainSingle().Which.Should().Be(Strings.DeleteBlocked);
        (await ServerEmployeeAsync("Олим ака")).IsActive.Should().BeFalse();
        vm.Rows.Should().NotContain(olim, "«Faol» filtri — ro'yxatdan chiqdi");
        vm.Filter = EmployeeFilter.Inactive;
        vm.Rows.Should().ContainSingle().Which.Should().BeSameAs(olim);
    }

    [AvaloniaFact]
    public async Task Server_refusal_EMPLOYEE_HAS_HISTORY_also_offers_inactive()
    {
        var vm = await PageAsync();
        var sanjar = Row(vm, "Санжар");
        var e = await ServerEmployeeAsync("Санжар");
        await _other.PostAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(e.Id, AttendanceType.In, new DateTimeOffset(2026, 10, 1, 8, 0, 0, Uz)));
        sanjar.CanDelete.Should().BeTrue("ekran hali eski holatda");
        _dialogs.Choices.Enqueue(-1); // oynani yopdi — hech narsa
        await vm.DeleteAsync(sanjar);
        _dialogs.Messages.Should().HaveCount(2).And.HaveElementAt(1, Strings.DeleteBlocked);
        (await ServerEmployeeAsync("Санжар")).IsActive.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task Branch_pay_mode_and_schedule()
    {
        var branch = await _other.PostAsync<BranchDto>(ApiV2.Routes.Branches, new CreateBranchRequest("Ombor"));
        var schedules = await _other.GetAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules);
        var vm = await PageAsync();
        vm.HasBranches.Should().BeTrue();
        var row = Row(vm, "Санжар");
        row.Branch.Should().BeSameAs(vm.BranchChoices[0], "belgilanmagan");
        row.Branch = vm.BranchChoices.Single(b => b.Id == branch.Id);
        row.PayModeIndex = 1;
        await vm.WhenSavedAsync();
        var server = await ServerEmployeeAsync("Санжар");
        (server.BranchId, server.CalcMode).Should().Be((branch.Id, CalcMode.Schedule));

        vm.BranchFilter = vm.BranchFilters.Single(b => b.Id == branch.Id);
        vm.Rows.Select(r => r.Name).Should().Equal("Санжар");
        vm.BranchFilter = vm.BranchFilters.Last(); // belgilanmagan
        vm.Rows.Select(r => r.Name).Should().Equal("Олим ака");
        vm.BranchFilter = vm.BranchFilters[0];

        schedules.Should().NotBeEmpty("namuna jadvallar");
        row.ScheduleText.Should().Be(Strings.ScheduleChoose);
        vm.DefaultFrom(row.Line).Should().Be(new DateOnly(2026, 10, 1), "birinchi biriktirish — ochiq oy boshidan");
        var assign = new V2AssignScheduleViewModel(_apis.Last(), row, schedules, vm.DefaultFrom(row.Line), new DateOnly(2026, 10, 12));
        assign.SelectedChoice = assign.Choices.First(c => c.Schedule?.Kind == Core.Domain.ScheduleKind.Weekly);
        await assign.AssignAsync();
        assign.Error.Should().BeNull();
        await vm.LoadAsync();
        row.ScheduleText.Should().Be(assign.SelectedChoice.Label);
        (await ServerEmployeeAsync("Санжар")).ScheduleFrom.Should().Be(new DateOnly(2026, 10, 1));
        vm.DefaultFrom(row.Line).Should().Be(new DateOnly(2026, 10, 12), "keyingi biriktirish — bugundan");
    }

    [AvaloniaFact]
    public async Task Face_is_uploaded_shown_and_removed()
    {
        var vm = await PageAsync();
        var row = Row(vm, "Олим ака");
        row.HasFace.Should().BeFalse();
        row.FaceTip.Should().Be(Strings.FaceTip(false));

        var png = Path.Combine(_temp, "face.png");
        using (var bmp = new SkiaSharp.SKBitmap(1600, 1200))
        {
            using (var canvas = new SkiaSharp.SKCanvas(bmp))
                canvas.Clear(SkiaSharp.SKColors.Bisque);
            using var data = SkiaSharp.SKImage.FromBitmap(bmp).Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(png, data.ToArray());
        }
        _dialogs.Image = png;
        _dialogs.Choices.Enqueue(0); // «Rasm yuklash»
        await vm.FaceAsync(row);
        vm.Error.Should().BeNull();
        row.HasFace.Should().BeTrue("PNG → siqilgan JPEG serverga");

        _dialogs.Choices.Enqueue(0); // «Ko'rish»
        await vm.FaceAsync(row);
        _dialogs.Images.Should().ContainSingle().Which.Take(2).Should().Equal(0xFF, 0xD8);

        _dialogs.Choices.Enqueue(2); // «O'chirish»
        await vm.FaceAsync(row);
        row.HasFace.Should().BeFalse();

        var bad = Path.Combine(_temp, "bad.jpg");
        await File.WriteAllTextAsync(bad, "rasm emas");
        _dialogs.Image = bad;
        _dialogs.Choices.Enqueue(0);
        await vm.FaceAsync(row);
        vm.Error.Should().Be(Strings.ImageUnreadable);
        row.HasFace.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task Day_overrides_are_written_and_cleared()
    {
        var api = _apis.First();
        var e = await ServerEmployeeAsync("Олим ака");
        var day = new DateOnly(2026, 10, 5);
        await V2EmployeeDays.SetOffAsync(api, e.Id, day, "to'y");
        await V2EmployeeDays.SetShiftAsync(api, e.Id, day.AddDays(1), new TimeOnly(9, 30), 240, null, "smena almashdi");
        await V2EmployeeDays.SetExcusedAsync(api, e.Id, day.AddDays(2), paid: true, "kasal");
        await V2EmployeeDays.ClearAsync(api, e.Id, day, "xato kiritilgan");
        var audit = await api.GetAsync<AuditPageDto>(ApiV2.Routes.Audit + $"?employeeId={e.Id}");
        audit.Items.Should().HaveCountGreaterThanOrEqualTo(4, "dam, smena, sababli, bekor — hammasi yozildi");
        await FluentActions.Awaiting(() => V2EmployeeDays.SetShiftAsync(api, Guid.NewGuid(), day, new TimeOnly(9, 0), 60, null, "x"))
            .Should().ThrowAsync<ApiException>();
    }

    /// <summary>R1: qo'lda Kunlik — ikkala ekranda ko'k kursiv; Xodimlar «↺» — karta va ochiq oy qatori avtoga (Oylik turtki bilan ko'radi).</summary>
    [AvaloniaFact]
    public async Task Manual_daily_rate_is_italic_and_resets_to_auto()
    {
        await _other.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Бекзод", MonthlySalary: 6_000_000));
        var days = (await _other.GetAsync<SettingsDto>(ApiV2.Routes.Settings)).DaysInMonth;
        var auto = Core.Domain.PayrollMath.DailyRate(6_000_000, days);
        var vm = await PageAsync();
        var payroll = new PayrollPageViewModel(await ApiAsync("admin", _password, "pc-2"), UserRole.Admin, () => _dialogs);
        await payroll.LoadAsync();
        var line = payroll.Rows.Single(r => r.Name == "Бекзод");
        line.IsManualDaily.Should().BeFalse();
        line.DailyFontStyle.Should().Be(FontStyle.Normal);

        line.DailyText = "250000";
        line.IsManualDaily.Should().BeTrue("optimistik");
        await payroll.WhenSavedAsync();
        line.IsManualDaily.Should().BeTrue("server tasdiqladi");
        line.DailyFontStyle.Should().Be(FontStyle.Italic);

        await vm.OnNudge(new SyncNudge(SyncTopic.Employees));
        var row = Row(vm, "Бекзод");
        (row.Line.DailyRate, row.IsManualDaily, row.CanResetDaily).Should().Be((250_000L, true, true));
        row.DailyFontStyle.Should().Be(FontStyle.Italic);

        row.ResetDailyCommand.Execute(null);
        row.IsManualDaily.Should().BeFalse("optimistik");
        await vm.WhenSavedAsync();
        vm.Error.Should().BeNull();
        (row.Line.DailyRate, row.IsManualDaily, row.DailyFontStyle).Should().Be((auto, false, FontStyle.Normal));

        await payroll.OnNudge(new SyncNudge(SyncTopic.Employees));
        (line.Line.DailyRate, line.IsManualDaily).Should().Be((auto, false), "ochiq oy qatori ham avtoga");
    }

    [AvaloniaFact]
    public async Task Rahbar_sees_everything_read_only()
    {
        var vm = await PageAsync("rahbar", UserRole.Rahbar);
        vm.Rows.Should().HaveCount(2);
        vm.IsReadOnly.Should().BeTrue();
        var row = Row(vm, "Олим ака");
        row.SalaryText = "9";
        await vm.WhenSavedAsync();
        row.Line.MonthlySalary.Should().Be(6_000_000);
        await vm.NewEmployeeAsync();
        await vm.DeleteAsync(row);
        vm.Rows.Should().HaveCount(2);
        _dialogs.Messages.Should().BeEmpty();
        vm.Error.Should().BeNull("serverga umuman yuborilmadi (NO_PERMISSION xatosi ham yo'q)");
        row.ScheduleText.Should().Be(Strings.ScheduleNone);
        (row.IsManualDaily, row.CanResetDaily).Should().Be((true, false), "«↺» faqat yozuvchi rolda");
    }

    [AvaloniaFact]
    public async Task Nudge_keeps_rows_and_the_cell_being_edited()
    {
        var vm = await PageAsync();
        var edited = Row(vm, "Олим ака");
        vm.SelectedRow = edited;
        edited.IsEditing = true;
        var raised = new List<string?>();
        edited.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        var current = await ServerEmployeeAsync("Олим ака");
        await _other.PatchAsync<EmployeeV2Dto>(ApiV2.Routes.Employee(current.Id), new UpdateEmployeeRequest(Note: "yangi", RowVersion: current.RowVersion));

        await vm.OnNudge(new SyncNudge(SyncTopic.Employees));
        Row(vm, "Олим ака").Should().BeSameAs(edited);
        vm.SelectedRow.Should().BeSameAs(edited);
        edited.Line.Note.Should().Be("yangi");
        raised.Should().NotContain([nameof(EmployeeRow.NoteText), nameof(EmployeeRow.NameText), ""]);
    }
}

/// <summary>B2.2 «kesilmaydi»: eng uzun ism/izoh (qisqaradi, ToolTip), raqamlar, tanlovlar, sarlavhalar — 3 tilda, 1536 (eski ekran testi kabi).</summary>
public sealed class V2EmployeesLayoutTests : IDisposable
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
    public async Task Longest_values_and_headers_fit(string lang)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        var longName = new string('Ш', 60) + " " + new string('Ж', 39); // 100 belgi (server chegarasi)
        var longNote = new string('ю', 100);
        var branch = new BranchDto(Guid.NewGuid(), "Bosh ofis (markaziy)", 0, "v");
        var schedule = new ScheduleDto(Guid.NewGuid(), "12 soat 08:00–20:00", ScheduleKind.Weekly, "08:00", 720, 60, [1, 2, 3, 4, 5, 6], 0, 0, true, "v");
        EmployeeV2Dto E(string name, string? note, long salary, long daily, CalcMode mode, Guid? sched, bool active = true, string tabel = "1000999") =>
            new(Guid.NewGuid(), name, tabel, note, active, branch.Id, mode, salary, daily, sched, null, true, false, DateTimeOffset.UnixEpoch, "v",
                DailyRateIsManual: true); // «↺» ham ko'rinadi — amallar ustuni eng keng holatda
        var api = new FakeApi(
        [
            E(longName, longNote, 20_000_000, 1_266_667, CalcMode.Schedule, schedule.Id),
            E("Олим ака", null, 999_999_999, 99_999_999, CalcMode.Daily, null, active: false),
        ], [branch], [schedule]);
        var vm = new EmployeesPageViewModel(api, UserRole.Admin, () => null);
        await vm.LoadAsync();
        vm.Filter = EmployeeFilter.All;
        vm.Error.Should().BeNull();

        var page = new EmployeesPage { DataContext = vm };
        _window = new Window { Content = new Border { Margin = new Thickness(232, 0, 0, 0), Child = page }, Width = 1536, Height = 792 };
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        _window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        _window.UpdateLayout();
        var grid = page.GetVisualDescendants().OfType<DataGrid>().First();
        grid.Columns.Where(c => c.IsVisible).Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(grid.Bounds.Width + 0.5, "gorizontal scroll yo'q");

        var trimmed = new HashSet<string?> { "name", "note", "schedule" }; // «…» bilan qisqaradi, to'liq matn ToolTip'da
        var checkedCells = 0;
        foreach (var row in grid.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsVisible))
            foreach (var column in grid.Columns.Where(c => c.IsVisible))
            {
                if (column.GetCellContent(row) is not { } child || child.FindAncestorOfType<DataGridCell>() is not { } cell)
                    continue;
                if (trimmed.Contains(column.Tag as string))
                {
                    var tb = child as TextBlock ?? child.GetVisualDescendants().OfType<TextBlock>().First();
                    (tb.TextTrimming != TextTrimming.None && tb.TextWrapping == TextWrapping.NoWrap).Should().BeTrue($"{lang}: «{column.Header}» bir qatorda «…» bilan");
                    continue;
                }
                if (child is ComboBox { Classes: var classes } branchCombo && classes.Contains("branch"))
                {
                    // Tarmoq nomi foydalanuvchiniki (uzun bo'lishi mumkin) — «…» bilan; o'zimizning «Belgilanmagan» to'liq sig'sin
                    var shown = branchCombo.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == branch.Name);
                    shown.TextTrimming.Should().NotBe(TextTrimming.None);
                    ComboNeed(branchCombo, Strings.BranchUnassigned).Should().BeLessThanOrEqualTo(cell.Bounds.Width - 1, $"{lang}: «{Strings.BranchUnassigned}»");
                    continue;
                }
                var need = child is ComboBox combo ? ComboNeed(combo) : Measure.Required(child);
                need.Should().BeLessThanOrEqualTo(cell.Bounds.Width - 1, $"{lang}: «{column.Header}» ustunida «{Measure.Text(child)}»");
                checkedCells++;
            }
        checkedCells.Should().Be(2 * 6, "Tabel, Oklad, Kunlik, Hisob usuli, Holat, amallar");

        foreach (var header in grid.GetVisualDescendants().OfType<DataGridColumnHeader>().Where(h => h.IsVisible && h.Bounds.Width > 0 && h.Content is string))
        {
            var presenter = header.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
            var tb = header.GetVisualDescendants().OfType<TextBlock>().First();
            Measure.TextWidth((string)header.Content!, tb.FontSize, tb.FontWeight)
                .Should().BeLessThanOrEqualTo(presenter.Bounds.Width - presenter.Padding.Left - presenter.Padding.Right + 0.5, $"{lang}: sarlavha «{header.Content}»");
        }

        foreach (var tb in page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.TextWrapping == TextWrapping.NoWrap
                     && t.TextTrimming == TextTrimming.None && t.FindAncestorOfType<DataGrid>() is null && !string.IsNullOrEmpty(t.Text)
                     && t.FindAncestorOfType<WrapPanel>() is null)) // yuqori panel — mazmunga qarab o'lchanadi va o'raladi, kesilmaydi
            Measure.TextWidth(tb.Text!, tb.FontSize, tb.FontWeight).Should().BeLessThanOrEqualTo(tb.Bounds.Width + 0.5, $"{lang}: «{tb.Text}»");
    }

    /// <summary>ComboBox: eng uzun tanlov matni + o'q tugmasi joyi (tanlangan matn kesilmasin).</summary>
    private static double ComboNeed(ComboBox combo, string? only = null)
    {
        var presenter = combo.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(p => p.Name == "ContentPresenter");
        var tb = presenter.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
        var size = tb?.FontSize ?? 14;
        var weight = tb?.FontWeight ?? FontWeight.Normal;
        var texts = only is not null ? [only] : combo.Items.Select(i => i?.ToString() ?? "");
        var longest = texts.Select(t => Measure.TextWidth(t, size, weight)).DefaultIfEmpty(0).Max();
        var chrome = combo.Bounds.Width - presenter.Bounds.Width + presenter.Padding.Left + presenter.Padding.Right;
        return longest + chrome + combo.Margin.Left + combo.Margin.Right;
    }

    private sealed class FakeApi(List<EmployeeV2Dto> employees, List<BranchDto> branches, List<ScheduleDto> schedules) : IOylikApi
    {
        public UserSession? Session => null;
        public ApiState State => ApiState.Online;
        public event Action? SessionExpired { add { } remove { } }
        public event Action<ApiState>? StateChanged { add { } remove { } }
        public event Action<SyncNudge>? Nudged { add { } remove { } }
        public event Action<RealtimeState>? RealtimeChanged { add { } remove { } }

        public Task<T> GetAsync<T>(string path, CancellationToken ct = default)
        {
            object result = path switch
            {
                ApiV2.Routes.Settings => new SettingsDto("Demo", 26, 8, true, new SettingsPolicyDto(10, OvertimeMode.None), "v"),
                ApiV2.Routes.Branches => branches,
                ApiV2.Routes.Schedules => schedules,
                ApiV2.Routes.Periods => new List<PeriodDto>(),
                _ when path.StartsWith(ApiV2.Routes.Employees) => employees,
                _ => throw new InvalidOperationException(path),
            };
            return Task.FromResult((T)result);
        }

        public Task<HealthResponse> CheckAsync(CancellationToken ct = default) => throw new NotSupportedException();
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
