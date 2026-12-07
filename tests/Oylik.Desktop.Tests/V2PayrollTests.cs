using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;

namespace Oylik.Desktop.Tests;

/// <summary>Dialoglar: tasdiq va tanlov natijasi oldindan beriladi, xabarlar yoziladi.</summary>
internal sealed class ScriptedDialogs : IDialogs
{
    public bool Confirm { get; set; } = true;

    /// <summary>Ketma-ket tasdiq javoblari (tugasa — <see cref="Confirm"/>).</summary>
    public Queue<bool> ConfirmAnswers { get; } = new();
    public Queue<int> Choices { get; } = new();
    public List<string> Messages { get; } = [];
    public int Shown { get; private set; }
    public string? Image { get; set; }
    public List<byte[]> Images { get; } = [];

    public Task<bool> ConfirmAsync(string message, string? yes = null, string? no = null, bool defaultNo = false)
    {
        Messages.Add(message);
        return Task.FromResult(ConfirmAnswers.TryDequeue(out var answer) ? answer : Confirm);
    }

    public Task MessageAsync(string title, string message)
    {
        Messages.Add(message);
        return Task.CompletedTask;
    }

    public Task<int> ChooseAsync(string title, string message, params string[] options)
    {
        Messages.Add(message);
        return Task.FromResult(Choices.Count > 0 ? Choices.Dequeue() : -1);
    }

    public string? OpenExcel { get; set; }
    public Task<string?> PickOpenExcelAsync() => Task.FromResult(OpenExcel);
    public string? OpenLegacyExport { get; set; }
    public Task<string?> PickOpenLegacyExportAsync() => Task.FromResult(OpenLegacyExport);
    public Task<string?> PickImageAsync() => Task.FromResult(Image);

    public Task ShowImageAsync(string title, byte[] image)
    {
        Images.Add(image);
        return Task.CompletedTask;
    }
    public string? SaveExcel { get; set; }
    public List<string> SaveExcelNames { get; } = [];
    public Task<string?> PickSaveExcelAsync(string suggestedName)
    {
        SaveExcelNames.Add(suggestedName);
        return Task.FromResult(SaveExcel);
    }
    public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);

    public Task ShowDialogAsync(Window dialog)
    {
        Shown++;
        return Task.CompletedTask;
    }

    public Queue<string?> Prompts { get; } = new();
    public Queue<Func<string[], string[]?>> Fields { get; } = new();
    public List<string[]> FieldDefaults { get; } = [];

    /// <summary>Navbatdagi javob; berilgan qiymatlar (standart) <see cref="FieldDefaults"/> ga yoziladi.</summary>
    public Task<string[]?> PromptFieldsAsync(string title, string message, params (string Label, string Value, string? Watermark)[] fields)
    {
        Messages.Add(message);
        var defaults = fields.Select(f => f.Value).ToArray();
        FieldDefaults.Add(defaults);
        return Task.FromResult(Fields.Count > 0 ? Fields.Dequeue()(defaults) : null);
    }

    public Task<string?> PromptAsync(string title, string message, string? watermark = null)
    {
        Messages.Add(message);
        return Task.FromResult(Prompts.Count > 0 ? Prompts.Dequeue() : null);
    }
}

/// <summary>B2.1: Oylik ekrani serverga qarshi (jarayon ichidagi TestServer, haqiqiy v2 API).</summary>
public sealed class V2PayrollTests : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly ScriptedDialogs _dialogs = new();
    private Window? _window;
    private string _apiKey = "";
    private string _password = "";
    private OylikApi _other = null!;
    private Guid _periodId;

    public async Task InitializeAsync()
    {
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _other = await ApiAsync("admin", _password, "other-pc");
        await _other.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Олим ака", 6_000_000, 230_769, 10),
            new ImportRowDto("Санжар", 5_200_000, 200_000, 12),
            new ImportRowDto("Сардор", 4_000_000, 153_846, 0),
        ]));
        _periodId = (await _other.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single().Id;
        await _other.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234-5678"));
    }

    public async Task DisposeAsync()
    {
        _window?.Close();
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

    private async Task<PayrollPageViewModel> PageAsync(string login = "admin", UserRole role = UserRole.Admin)
    {
        var api = await ApiAsync(login, login == "admin" ? _password : "1234-5678", "pc-" + login);
        var vm = new PayrollPageViewModel(api, role, () => _dialogs, today: () => new DateOnly(2026, 10, 12));
        await vm.LoadAsync();
        return vm;
    }

    private Task<PayrollPageDto> ServerPageAsync() => _other.GetAsync<PayrollPageDto>(ApiV2.Routes.Period(_periodId));

    private async Task<PayrollLineDto> ServerLineAsync(string name) => (await ServerPageAsync()).Lines.Single(l => l.FullName == name);

    private static PayrollLineRow Row(PayrollPageViewModel vm, string name) => vm.Rows.Single(r => r.Name == name);

    private async Task PatchOtherAsync(string name, UpdateLineRequest req)
    {
        var line = await ServerLineAsync(name);
        await _other.PatchAsync<LineUpdateResponse>(ApiV2.Routes.Line(_periodId, line.EmployeeId), req with { RowVersion = line.RowVersion });
    }

    [AvaloniaFact]
    public async Task Opens_the_open_month_with_rows_and_totals()
    {
        var vm = await PageAsync();
        vm.MonthLabel.Should().Be(Strings.MonthLabel(new Core.Domain.MonthKey(2026, 10)));
        vm.IsOpen.Should().BeTrue();
        vm.IsGridReadOnly.Should().BeFalse();
        vm.Rows.Select(r => r.Name).Should().Equal("Олим ака", "Санжар", "Сардор");
        vm.Rows.Select(r => r.No).Should().Equal(1, 2, 3);
        vm.SumCount.Should().Be("3");
        vm.SumDays.Should().Be("22");
        vm.SumTotal.Should().Be(Core.Domain.NumberText.Money(10 * 230_769 + 12 * 200_000));
        vm.HasPeriodAction.Should().BeTrue();
        vm.PeriodActionText.Should().Be(Strings.ClosePeriod);

        vm.SearchText = "сар";
        vm.Rows.Select(r => r.Name).Should().Equal("Сардор");
        vm.SumCount.Should().Be("1");
    }

    [AvaloniaFact]
    public async Task Edit_is_shown_at_once_and_confirmed_by_the_server()
    {
        var vm = await PageAsync();
        var row = Row(vm, "Олим ака");
        row.DaysText = "15";
        row.Line.DaysWorked.Should().Be(15, "optimistik — javobni kutmay");
        row.DaysText.Should().Be("15");
        await vm.WhenSavedAsync();

        row.Confirmed.DaysWorked.Should().Be(15);
        row.Line.Total.Should().Be(15 * 230_769, "Jami serverda hisoblanadi (R2)");
        (await ServerLineAsync("Олим ака")).DaysWorked.Should().Be(15);
        vm.SumDays.Should().Be("27");
        vm.Error.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task Fast_edits_of_one_row_go_in_order_with_fresh_row_versions()
    {
        var vm = await PageAsync();
        var row = Row(vm, "Санжар");
        row.SalaryText = "7"; // qisqa kiritish: 7 → 7 000 000
        row.DaysText = "20";
        row.DailyText = "250000";
        row.Line.MonthlySalary.Should().Be(7_000_000);
        row.Line.DaysWorked.Should().Be(20);
        row.Line.DailyRate.Should().Be(250_000);
        await vm.WhenSavedAsync();

        vm.Error.Should().BeNull("ikkinchi/uchinchi yozuv eski RowVersion bilan 409 olmasin");
        var server = await ServerLineAsync("Санжар");
        (server.MonthlySalary, server.DaysWorked, server.DailyRate).Should().Be((7_000_000L, 20m, 250_000L));
        row.Line.Should().Be(server);
    }

    [AvaloniaFact]
    public async Task Failed_write_is_reverted_and_the_reason_shown()
    {
        var vm = await PageAsync();
        await _other.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(_periodId), new ClosePeriodRequest(Force: true));

        var row = Row(vm, "Олим ака");
        row.DaysText = "5";
        row.Line.DaysWorked.Should().Be(5);
        await vm.WhenSavedAsync();
        await vm.LoadAsync(); // xato yo'lidagi qayta yuklash tugashi

        Row(vm, "Олим ака").Line.DaysWorked.Should().Be(10, "PATCH xatosi — qiymat qaytdi");
        vm.IsClosed.Should().BeTrue("yopilgani ko'rinadi");
        vm.IsGridReadOnly.Should().BeTrue();
        (await ServerLineAsync("Олим ака")).DaysWorked.Should().Be(10);
    }

    /// <summary>B4 (2e): server chegarasidan katta stavka — 400, qiymat qaytadi, sabab UI tilida (chegara bilan).</summary>
    [AvaloniaFact]
    public async Task Rate_above_the_server_limit_is_reverted_with_the_limit_shown()
    {
        var vm = await PageAsync();
        var row = Row(vm, "Олим ака");
        row.DailyText = (ApiV2.MaxMoney + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await vm.WhenSavedAsync();

        vm.Error.Should().Contain(Strings.Domain(new Core.Domain.DomainException(Core.Domain.DomainError.InvalidAmount, "")))
            .And.Contain(Core.Domain.NumberText.Money(ApiV2.MaxMoney));
        Row(vm, "Олим ака").Line.DailyRate.Should().Be(230_769, "qiymat qaytdi");
        (await ServerLineAsync("Олим ака")).DailyRate.Should().Be(230_769);
    }

    [AvaloniaFact]
    public async Task Invalid_input_is_rejected_without_a_request()
    {
        var vm = await PageAsync();
        var row = Row(vm, "Олим ака");
        row.DaysText = "40";
        row.SalaryText = "abc";
        row.Line.DaysWorked.Should().Be(10);
        row.Line.MonthlySalary.Should().Be(6_000_000);
        vm.Error.Should().Be(Strings.InvalidNumber);
        row.HasPendingSaves.Should().BeFalse();
    }

    [AvaloniaTheory]
    [InlineData(0, 3)] // «Hozirgisi qolsin»
    [InlineData(1, 7)] // «Meniki yozilsin»
    public async Task Conflict_shows_the_current_value_and_lets_the_user_choose(int choice, int expected)
    {
        var vm = await PageAsync();
        await PatchOtherAsync("Олим ака", new UpdateLineRequest(DaysWorked: 3)); // boshqa joyda o'zgardi
        _dialogs.Choices.Enqueue(choice);

        Row(vm, "Олим ака").DaysText = "7";
        await vm.WhenSavedAsync();

        _dialogs.Messages.Should().ContainSingle().Which.Should().Contain("Олим ака").And.Contain($"{Strings.ColDays} 3");
        Row(vm, "Олим ака").Line.DaysWorked.Should().Be(expected);
        (await ServerLineAsync("Олим ака")).DaysWorked.Should().Be(expected);
        vm.Error.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task Nudge_reload_keeps_rows_selection_and_the_cell_being_edited()
    {
        var vm = await PageAsync();
        var edited = Row(vm, "Олим ака");
        var other = Row(vm, "Санжар");
        vm.SelectedRow = edited;
        edited.IsEditing = true;
        var raised = new List<string?>();
        edited.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await PatchOtherAsync("Олим ака", new UpdateLineRequest(MonthlySalary: 9_000_000));
        await PatchOtherAsync("Санжар", new UpdateLineRequest(DaysWorked: 4));
        await vm.OnNudge(new SyncNudge(SyncTopic.Payroll, Id: Guid.NewGuid())); // boshqa oy — o'qilmaydi
        other.Line.DaysWorked.Should().Be(12);

        await vm.OnNudge(new SyncNudge(SyncTopic.Payroll, Id: _periodId));
        Row(vm, "Санжар").Should().BeSameAs(other, "qator obyektlari o'sha — DataGrid joriy katagi va fokus saqlanadi");
        Row(vm, "Олим ака").Should().BeSameAs(edited);
        vm.SelectedRow.Should().BeSameAs(edited);
        other.Line.DaysWorked.Should().Be(4);
        edited.Line.MonthlySalary.Should().Be(9_000_000);
        raised.Should().NotContain([nameof(PayrollLineRow.SalaryText), nameof(PayrollLineRow.DaysText), ""],
            "tahrirdagi qatorning tahrirlanadigan qiymatlari terilayotgan matnni bosmaydi");
        raised.Should().Contain(nameof(PayrollLineRow.TotalText));
    }

    [AvaloniaFact]
    public async Task Rahbar_sees_the_month_read_only()
    {
        var vm = await PageAsync("rahbar", UserRole.Rahbar);
        vm.Rows.Should().HaveCount(3);
        vm.IsGridReadOnly.Should().BeTrue();
        vm.HasPeriodAction.Should().BeFalse();
        Row(vm, "Олим ака").DaysText = "20";
        await vm.WhenSavedAsync();
        Row(vm, "Олим ака").Line.DaysWorked.Should().Be(10);
        (await ServerLineAsync("Олим ака")).DaysWorked.Should().Be(10);
    }

    /// <summary>B4 (2c): bo'sh qator olib tashlanadi va «Xodim qo'shish» ro'yxatiga tushadi; kunli qator — LINE_NOT_EMPTY; qaytarib qo'shish.</summary>
    [AvaloniaFact]
    public async Task Removed_line_can_be_added_back_from_the_missing_employees_menu()
    {
        var vm = await PageAsync();
        vm.MissingEmployees.Should().BeEmpty();
        vm.HasMissingEmployees.Should().BeFalse();

        await vm.RemoveLineAsync(Row(vm, "Олим ака")); // 10 kun
        vm.Error.Should().Be(Strings.LineNotEmpty);
        vm.Rows.Should().HaveCount(3);

        await vm.RemoveLineAsync(Row(vm, "Сардор")); // 0 kun
        vm.Rows.Select(r => r.Name).Should().Equal("Олим ака", "Санжар");
        vm.MissingEmployees.Select(m => m.Name).Should().Equal("Сардор");
        vm.HasMissingEmployees.Should().BeTrue();

        var rahbar = await PageAsync("rahbar", UserRole.Rahbar);
        rahbar.HasMissingEmployees.Should().BeFalse("faqat ko'rish");

        var missing = vm.MissingEmployees.Single();
        missing.Add.Execute(missing.Id);
        await vm.AddLineCommand.ExecutionTask!;
        vm.Error.Should().BeNull();
        vm.Rows.Select(r => r.Name).Should().Equal("Олим ака", "Санжар", "Сардор");
        vm.MissingEmployees.Should().BeEmpty();
        (await ServerPageAsync()).Lines.Should().HaveCount(3);
    }

    [AvaloniaFact]
    public async Task Close_then_new_month_then_reopen_chain()
    {
        var vm = await PageAsync();
        await vm.PeriodActionCommand.ExecuteAsync(null);
        vm.IsClosed.Should().BeTrue();
        vm.PeriodActionText.Should().Be(Strings.NewPeriod);
        vm.CanReopen.Should().BeTrue();

        await vm.PeriodActionCommand.ExecuteAsync(null);
        vm.MonthLabel.Should().Be(Strings.MonthLabel(new Core.Domain.MonthKey(2026, 11)));
        vm.IsOpen.Should().BeTrue();
        vm.PrevMonthCommand.CanExecute(null).Should().BeTrue();

        await vm.PrevMonthCommand.ExecuteAsync(null);
        vm.MonthLabel.Should().Be(Strings.MonthLabel(new Core.Domain.MonthKey(2026, 10)));
        _dialogs.Messages.Clear();
        _dialogs.Confirm = false;
        await vm.ReopenAsync();
        vm.IsClosed.Should().BeTrue("bekor qilindi");
        _dialogs.Confirm = true;
        await vm.ReopenAsync();
        vm.IsOpen.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task Close_with_unconfirmed_events_asks_and_can_close_anyway()
    {
        PayrollPageViewModel.UnconfirmedCount(["UNCONFIRMED_EVENTS:4"]).Should().Be(4);
        PayrollPageViewModel.UnconfirmedCount(["OTHER:1"]).Should().BeNull();
        PayrollPageViewModel.UnconfirmedCount([]).Should().BeNull();

        var vm = await PageAsync();
        _dialogs.Confirm = false;
        await vm.ClosePeriodAsync();
        vm.IsOpen.Should().BeTrue("tasdiqlanmadi");
    }

    [AvaloniaFact]
    public async Task Advances_window_adds_and_removes_and_the_row_follows()
    {
        var vm = await PageAsync();
        var row = Row(vm, "Сардор");
        var adv = new V2AdvancesViewModel(_apis.Last(), vm.Period!, row, vm.CanEditOpen, vm.ShortInputEnabled, new DateOnly(2026, 10, 12),
            () => vm.LoadAsync(), _dialogs);
        await adv.LoadAsync();
        adv.Items.Should().BeEmpty();
        adv.NewDate.Should().Be(new DateTime(2026, 10, 12));

        adv.NewAmountText = "500000";
        adv.AmountPreview.Should().Be("→ 500 000");
        await adv.AddAsync();
        adv.Error.Should().BeNull();
        adv.Items.Should().ContainSingle().Which.AmountText.Should().Be("500 000");
        row.Line.AdvanceTotal.Should().Be(500_000);
        row.Line.Remainder.Should().Be(-500_000);
        row.IsNegative.Should().BeTrue();
        adv.TotalText.Should().Be(Strings.AdvancesTotal("500 000"));

        await adv.RemoveAsync(adv.Items[0]);
        adv.Items.Should().BeEmpty();
        row.Line.AdvanceTotal.Should().Be(0);
    }

    /// <summary>
    /// B4 (3a): avans saqlandi, javob yo'qoldi — qayta urinish o'sha Id bilan, server ikkinchisini yozmaydi. Saqlangach keyingi qo'shish —
    /// yangi Id. Javobi yo'qolgan urinishdan keyin summa o'zgartirilsa — ID_CONFLICT: matn, ro'yxat yangilanadi, keyingi bosish — yangi avans.
    /// </summary>
    [AvaloniaFact]
    public async Task Lost_advance_response_is_retried_with_the_same_id_and_saved_once()
    {
        var lossy = new LostResponseApi(await ApiAsync("admin", _password, "pc-lossy"));
        var vm = new PayrollPageViewModel(lossy, UserRole.Admin, () => _dialogs, today: () => new DateOnly(2026, 10, 12));
        await vm.LoadAsync();
        var adv = new V2AdvancesViewModel(lossy, vm.Period!, Row(vm, "Сардор"), vm.CanEditOpen, vm.ShortInputEnabled, new DateOnly(2026, 10, 12),
            () => vm.LoadAsync(), _dialogs);
        await adv.LoadAsync();
        Guid IdOf(int i) => ((CreateAdvanceRequest)lossy.Posts[i].Body!).Id ?? Guid.Empty;

        lossy.LoseNext = path => path.EndsWith("/advances", StringComparison.Ordinal);
        adv.NewAmountText = "500000";
        await adv.AddAsync();
        adv.Error.Should().Be(Strings.SaveResultUnknown, "javob kelmadi — xom tarmoq xatosi emas");
        await adv.AddAsync(); // qayta urinish
        adv.Error.Should().BeNull();
        (await ServerLineAsync("Сардор")).AdvanceTotal.Should().Be(500_000, "server bir marta yozdi");
        adv.Items.Should().ContainSingle();
        IdOf(0).Should().NotBeEmpty().And.Be(IdOf(1));

        adv.NewAmountText = "100000";
        await adv.AddAsync();
        IdOf(2).Should().NotBe(IdOf(0), "saqlangach — yangi Id");
        (await ServerLineAsync("Сардор")).AdvanceTotal.Should().Be(600_000);

        lossy.LoseNext = path => path.EndsWith("/advances", StringComparison.Ordinal);
        adv.NewAmountText = "200000";
        await adv.AddAsync(); // saqlandi, javob yo'q
        adv.NewAmountText = "250000";
        await adv.AddAsync(); // o'sha Id, boshqa summa
        adv.Error.Should().Be(Strings.IdConflict);
        adv.Items.Should().HaveCount(3, "ro'yxat yangilandi — avvalgi urinish ko'rinadi");
        (await ServerLineAsync("Сардор")).AdvanceTotal.Should().Be(800_000);
        await adv.AddAsync();
        adv.Error.Should().BeNull();
        IdOf(5).Should().NotBe(IdOf(4));
        (await ServerLineAsync("Сардор")).AdvanceTotal.Should().Be(1_050_000);
    }

    /// <summary>B4 (3a): oy tashqarisidagi sana serverga yuborilmaydi (server matni emas — Strings); kalendar oy bilan cheklangan.</summary>
    [AvaloniaFact]
    public async Task Advance_date_outside_the_month_is_refused_before_sending()
    {
        var lossy = new LostResponseApi(await ApiAsync("admin", _password, "pc-dates"));
        var vm = new PayrollPageViewModel(lossy, UserRole.Admin, () => _dialogs, today: () => new DateOnly(2026, 10, 12));
        await vm.LoadAsync();
        var adv = new V2AdvancesViewModel(lossy, vm.Period!, Row(vm, "Сардор"), vm.CanEditOpen, vm.ShortInputEnabled, new DateOnly(2026, 10, 12),
            () => vm.LoadAsync(), _dialogs);
        (adv.MonthStart, adv.MonthEnd).Should().Be((new DateTime(2026, 10, 1), new DateTime(2026, 10, 31)));

        adv.NewDate = new DateTime(2026, 11, 2);
        adv.NewAmountText = "100000";
        await adv.AddAsync();
        adv.Error.Should().Be(Strings.AdvanceDateOutsideMonth(Strings.Month(new Core.Domain.MonthKey(2026, 10))));
        lossy.Posts.Should().BeEmpty();

        adv.NewDate = new DateTime(2026, 10, 31);
        await adv.AddAsync();
        adv.Error.Should().BeNull();
        (await ServerLineAsync("Сардор")).AdvanceTotal.Should().Be(100_000);
    }

    /// <summary>
    /// B4 (4b-B): 503 MAINTENANCE — «Server yo'q» emas (server tirik, o'qish ishlaydi): dialogda «texnik xizmatda» matni, hech narsa
    /// yozilmaydi; rejim o'chgach qayta bosish o'sha Id bilan saqlaydi.
    /// </summary>
    [AvaloniaFact]
    public async Task Maintenance_reply_is_a_message_not_server_unavailable()
    {
        var api = await ApiAsync("admin", _password, "pc-maintenance");
        var vm = new PayrollPageViewModel(api, UserRole.Admin, () => _dialogs, today: () => new DateOnly(2026, 10, 12));
        await vm.LoadAsync();
        var adv = new V2AdvancesViewModel(api, vm.Period!, Row(vm, "Сардор"), vm.CanEditOpen, vm.ShortInputEnabled, new DateOnly(2026, 10, 12),
            () => vm.LoadAsync(), _dialogs);
        async Task MaintenanceAsync(bool on)
        {
            using (var scope = _server.Services.CreateScope())
                await Oylik.Server.MaintenanceMode.SetAsync(scope.ServiceProvider.GetRequiredService<Oylik.Server.ServerDb>(), on, _server.Clock.GetUtcNow(), "test");
            await _server.Services.GetRequiredService<Oylik.Server.MaintenanceMode>().RefreshAsync(CancellationToken.None);
        }

        await MaintenanceAsync(true);
        adv.NewAmountText = "150000";
        await adv.AddAsync();
        adv.Error.Should().Be(Strings.ServerMaintenance);
        api.State.Should().Be(ApiState.Online, "server javob berdi — «Server yo'q» qatlami chiqmaydi");
        (await ServerLineAsync("Сардор")).AdvanceTotal.Should().Be(0);

        await MaintenanceAsync(false);
        await adv.AddAsync();
        adv.Error.Should().BeNull();
        (await ServerLineAsync("Сардор")).AdvanceTotal.Should().Be(150_000);
    }

    [AvaloniaFact]
    public async Task Attendance_hint_copies_days_into_the_row()
    {
        var sardor = await ServerLineAsync("Сардор");
        foreach (var day in new[] { 1, 2, 3 })
        {
            await _other.PostAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(sardor.EmployeeId, AttendanceType.In, new DateTimeOffset(2026, 10, day, 8, 0, 0, Uz)));
            await _other.PostAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(sardor.EmployeeId, AttendanceType.Out, new DateTimeOffset(2026, 10, day, 18, 0, 0, Uz)));
        }
        var vm = await PageAsync();
        vm.HasAttendance.Should().BeTrue();
        var row = Row(vm, "Сардор");
        row.HasAttendanceHint.Should().BeTrue();
        row.CanCopyAttendance.Should().BeTrue();
        row.AttendanceText.Should().StartWith("3 ");

        await vm.CopyAttendanceAsync(row);
        row.Line.DaysWorked.Should().Be(3);
        row.AttendanceMatches.Should().BeTrue();
        row.CanCopyAttendance.Should().BeFalse();
        (await ServerLineAsync("Сардор")).DaysWorked.Should().Be(3);
    }

    // ---------- Jadval (UI): tez terish buferi + Enter ----------

    private async Task<(PayrollPageViewModel Vm, DataGrid Grid)> ShowAsync()
    {
        var vm = await PageAsync();
        var page = new PayrollPage { DataContext = vm };
        _window = new Window { Content = page, Width = 1280, Height = 700 };
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        return (vm, page.GetVisualDescendants().OfType<DataGrid>().First());
    }

    private void TypeFast(DataGrid grid, params string[] keys)
    {
        foreach (var key in keys)
        {
            var target = TopLevel.GetTopLevel(grid)!.FocusManager!.GetFocusedElement() as Interactive ?? _window!;
            target.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = key });
        }
    }

    [AvaloniaFact]
    public async Task Fast_typing_then_enter_writes_to_the_server()
    {
        var (vm, grid) = await ShowAsync();
        grid.SelectedIndex = 0;
        grid.CurrentColumn = grid.Columns.Single(c => Equals(c.Tag, "days"));
        grid.Focus();
        Dispatcher.UIThread.RunJobs();

        TypeFast(grid, "2", "2"); // ikkinchi belgi editor fokus olishidan oldin — yo'qolmasin
        Dispatcher.UIThread.RunJobs();
        var box = grid.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible);
        box.Text.Should().Be("22");
        _window!.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();

        Row(vm, "Олим ака").Line.DaysWorked.Should().Be(22, "optimistik");
        await vm.WhenSavedAsync();
        (await ServerLineAsync("Олим ака")).DaysWorked.Should().Be(22);
        grid.SelectedIndex.Should().Be(1, "Enter — pastga");
    }
}

/// <summary>
/// B2.1 «kesilmaydi»: eng uzun kutilgan qiymatlar (oklad 20 mln, soatlik stavka, 143:33, −20 mln, «qarz 2 350 003», davomat)
/// har ustunda haqiqiy shrift o'lchovi bilan sig'adi; sarlavhalar va JAMI qatori ham; 1280 da gorizontal scroll yo'q. 3 til.
/// </summary>
public sealed class V2PayrollLayoutTests : IDisposable
{
    private Window? _window;

    public void Dispose()
    {
        _window?.Close();
        Strings.SetLanguage(UiLanguage.UzLatn);
    }

    private static double Horizontal(Thickness t) => t.Left + t.Right;

    private static PayrollLineDto Line(string name, long salary, long daily, decimal days, long total, long advance, long remainder,
        long debt = 0, decimal? attDays = null, decimal? attHours = null, CalcMode mode = CalcMode.Daily, int? minutes = null, long? hourly = null) =>
        new(Guid.NewGuid(), name, null, null, true, mode, salary, daily, days, total, advance, remainder, debt, null, attDays, attHours, minutes, hourly, false, "v1");

    private static PayrollPageDto LongestPage()
    {
        var period = new PeriodDto(Guid.NewGuid(), 2026, 9, PeriodStatus.Open, null, "v1");
        PayrollLineDto[] lines =
        [
            Line("Олим ака (тест)", 20_000_000, 1_266_667, 30.5m, 20_000_000, 0, 20_000_000, attDays: 31, attHours: 248),
            Line("Санжар", 20_000_000, 0, 0, 20_000_000, 0, 20_000_000, mode: CalcMode.Schedule, minutes: 143 * 60 + 33, hourly: 113_636),
            Line("Гайрат", 4_000_000, 153_846, 9, 1_384_614, 2_350_003, -965_389, debt: 2_350_003, attDays: 9, attHours: 72),
            Line("Жамшид", 20_000_000, 769_231, 0, 0, 20_000_000, -20_000_000, attDays: 28, attHours: 230),
        ];
        var summary = new PayrollSummaryDto(lines.Length, 0, 0, 0, 0);
        return new PayrollPageDto(period, lines, summary, [new BranchDto(Guid.NewGuid(), "Bosh ofis", 0, "v"), new BranchDto(Guid.NewGuid(), "Ombor", 1, "v")]);
    }

    [AvaloniaTheory]
    [InlineData("uz-Latn", 1280, 800)]
    [InlineData("uz-Cyrl", 1280, 800)]
    [InlineData("ru", 1280, 800)]
    [InlineData("ru", 1536, 792)]
    public async Task Longest_values_headers_and_totals_are_never_cut(string lang, int width, int height)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        var vm = new PayrollPageViewModel(new FakeApi(LongestPage()), UserRole.Admin, () => null);
        await vm.LoadAsync();
        vm.HasAttendance.Should().BeTrue();
        vm.HasMissingEmployees.Should().BeTrue();
        var page = new PayrollPage { DataContext = vm };
        // Qobiq: 232 px chap panel — ish maydoni oynadan torroq
        _window = new Window { Content = new Border { Margin = new Thickness(232, 0, 0, 0), Child = page }, Width = width, Height = height };
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        _window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        _window.UpdateLayout();
        var grid = page.GetVisualDescendants().OfType<DataGrid>().First();

        // Yuqori panel tugmalari (ichki qatorda — o'ralmaydi) sahifa ichida, kesilmaydi
        page.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddToMonthButton").IsEffectivelyVisible.Should().BeTrue();
        foreach (var button in page.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Content is string && b.FindAncestorOfType<DataGrid>() is null))
            button.TranslatePoint(new Point(button.Bounds.Width, 0), page)!.Value.X.Should().BeLessThanOrEqualTo(page.Bounds.Width + 0.5, $"{lang}: tugma «{button.Content}»");

        grid.Columns.Single(c => Equals(c.Tag, "attendance")).IsVisible.Should().BeTrue();
        grid.Columns.Where(c => c.IsVisible).Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(grid.Bounds.Width + 0.5, "gorizontal scroll yo'q");

        var nameColumn = grid.Columns[2];
        var checkedCells = 0;
        foreach (var row in grid.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsVisible))
            foreach (var column in grid.Columns.Where(c => c.IsVisible && c != nameColumn))
            {
                if (column.GetCellContent(row) is not { } child || child.FindAncestorOfType<DataGridCell>() is not { } cell)
                    continue;
                var need = Measure.Required(child);
                need.Should().BeLessThanOrEqualTo(cell.Bounds.Width - 1, $"{lang}: «{column.Header}» ustunida «{Measure.Text(child)}»");
                checkedCells++;
            }
        checkedCells.Should().BeGreaterThanOrEqualTo(4 * 7);
        vm.Rows.Should().Contain(r => r.DailyText == "113 636,00").And.Contain(r => r.DaysText == "143:33").And.Contain(r => r.RemainderText == Core.Domain.NumberText.Money(-20_000_000));

        foreach (var header in grid.GetVisualDescendants().OfType<DataGridColumnHeader>().Where(h => h.IsVisible && h.Bounds.Width > 0 && h.Content is string))
        {
            var presenter = header.GetVisualDescendants().OfType<ContentPresenter>().First();
            var tb = header.GetVisualDescendants().OfType<TextBlock>().First();
            var room = presenter.Bounds.Width - Horizontal(presenter.Padding);
            Measure.TextWidth((string)header.Content!, tb.FontSize, tb.FontWeight).Should().BeLessThanOrEqualTo(room + 0.5, $"{lang}: sarlavha «{header.Content}»");
        }

        var footer = page.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "Footer");
        foreach (var tb in footer.Children.OfType<TextBlock>().Where(t => Grid.GetColumnSpan(t) == 1))
            Measure.TextWidth(tb.Text ?? "", tb.FontSize, tb.FontWeight).Should().BeLessThanOrEqualTo(tb.Bounds.Width + 0.5, $"{lang}: JAMI «{tb.Text}»");

        foreach (var tb in page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.TextWrapping == TextWrapping.NoWrap
                     && t.TextTrimming == TextTrimming.None && t.FindAncestorOfType<DataGrid>() is null && !string.IsNullOrEmpty(t.Text)))
            Measure.TextWidth(tb.Text!, tb.FontSize, tb.FontWeight).Should().BeLessThanOrEqualTo(tb.Bounds.Width + 0.5, $"{lang}: «{tb.Text}»");
    }

    /// <summary>Faqat o'qish uchun soxta API (sahifa, oylar, sozlamalar).</summary>
    private sealed class FakeApi(PayrollPageDto page) : IOylikApi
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
                ApiV2.Routes.Periods => new List<PeriodDto> { page.Period },
                // B4 (2c): oyda yo'q faol xodim — «Xodim qo'shish» tugmasi ko'rinadi (eng keng yuqori panel)
                ApiV2.Routes.Employees => new List<EmployeeV2Dto>
                {
                    new(Guid.NewGuid(), "Sinov Xodim", null, null, true, null, CalcMode.Daily, 0, 0, null, null, false, false, DateTimeOffset.UnixEpoch, "v"),
                },
                _ when path == ApiV2.Routes.Period(page.Period.Id) => page,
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

/// <summary>Haqiqiy shrift (NotoSans) bilan matn kengligi va elementga kerakli joy.</summary>
internal static class Measure
{
    private static readonly Dictionary<string, SkiaSharp.SKTypeface> Faces = [];

    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    public static double TextWidth(string text, double size, FontWeight weight)
    {
        var file = (int)weight >= 700 ? "NotoSans-Bold.ttf" : (int)weight >= 600 ? "NotoSans-SemiBold.ttf" : "NotoSans-Regular.ttf";
        SkiaSharp.SKTypeface face;
        lock (Faces)
        {
            if (!Faces.TryGetValue(file, out face!))
                Faces[file] = face = SkiaSharp.SKTypeface.FromFile(Path.Combine(Repo(), "src", "Oylik.Desktop", "Assets", "Fonts", file));
        }
        using var paint = new SkiaSharp.SKPaint { Typeface = face, TextSize = (float)size };
        return paint.MeasureText(text);
    }

    private static double Horizontal(Thickness t) => t.Left + t.Right;

    public static string Text(Visual v) =>
        string.Join(" ", v.GetVisualDescendants().Prepend(v).OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));

    public static double Required(Visual v)
    {
        if (v is Control { IsVisible: false })
            return 0;
        var margin = v is Layoutable l ? Horizontal(l.Margin) : 0;
        switch (v)
        {
            case TextBlock tb:
                return TextWidth(tb.Text ?? "", tb.FontSize, tb.FontWeight) + margin + Horizontal(tb.Padding);
            case Control c when !double.IsNaN(c.Width):
                return c.Width + margin;
            case StackPanel { Orientation: Orientation.Horizontal } sp:
                var parts = sp.GetVisualChildren().Where(x => x is Control { IsVisible: true }).Select(Required).ToList();
                return parts.Sum() + sp.Spacing * Math.Max(0, parts.Count - 1) + margin;
        }
        var inner = v.GetVisualChildren().Select(Required).DefaultIfEmpty(0).Max();
        var chrome = v switch
        {
            Border b => Horizontal(b.Padding) + Horizontal(b.BorderThickness),
            ContentPresenter p => Horizontal(p.Padding) + Horizontal(p.BorderThickness),
            _ => 0,
        };
        return inner + chrome + margin;
    }
}
