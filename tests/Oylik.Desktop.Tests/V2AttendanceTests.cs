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

namespace Oylik.Desktop.Tests;

/// <summary>B2.3: Davomat ekrani serverga qarshi (TestServer, FakeClock 2026-10-12 dushanba 08:00 +05).</summary>
public sealed class V2AttendanceTests : IAsyncLifetime
{
    internal static readonly TimeZoneInfo Uz = TimeZoneInfo.CreateCustomTimeZone("UZ+5", TimeSpan.FromHours(5), "UZ+5", "UZ+5");
    /// <summary>Serverda saqlangan kun istisnosi (Sardor, oktyabr).</summary>
    private Core.Domain.ScheduleOverride Override(int day)
    {
        using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(_server.Services);
        var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Server.ServerDb>(scope.ServiceProvider);
        return db.ScheduleOverrides.Single(o => o.EmployeeId == _sardor && o.Date == new DateOnly(2026, 10, day));
    }

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly ScriptedDialogs _dialogs = new();
    private string _apiKey = "";
    private string _password = "";
    private OylikApi _other = null!;
    private Guid _olim, _sanjar, _sardor;

    public async Task InitializeAsync()
    {
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _other = await ApiAsync("admin", _password, "other-pc");
        await _other.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Олим ака", 6_000_000, 200_000, 0, BranchName: "1-tarmoq"),
            new ImportRowDto("Санжар", 5_200_000, 200_000, 0),
        ]));
        var employees = await _other.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees);
        _olim = employees.Single(e => e.FullName == "Олим ака").Id;
        _sanjar = employees.Single(e => e.FullName == "Санжар").Id;
        // Jadvalli xodim: Du–Sh 08:00–17:00 (namuna jadval), 1-oktabrdan
        var sardor = await _other.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Сардор", CalcMode: CalcMode.Schedule, MonthlySalary: 8_000_000));
        _sardor = sardor.Id;
        var daytime = (await _other.GetAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules)).First(s => s.Kind == ScheduleKind.Weekly);
        await _other.PutAsync<EmployeeV2Dto>(ApiV2.Routes.EmployeeSchedule(_sardor), new AssignScheduleRequest(daytime.Id, new DateOnly(2026, 10, 1)));

        await EventAsync(_olim, AttendanceType.In, At(5, 8));
        await EventAsync(_olim, AttendanceType.Out, At(5, 17)); // 9 soat — to'liq
        await EventAsync(_olim, AttendanceType.In, At(6, 8));
        await EventAsync(_olim, AttendanceType.Out, At(6, 11)); // 3 soat — kam
        await EventAsync(_olim, AttendanceType.In, At(7, 8));
        await EventAsync(_olim, AttendanceType.Out, At(7, 13)); // 5 soat — qisman
        await EventAsync(_olim, AttendanceType.In, At(9, 8)); // Ketdi yo'q — tasdiqlash kerak
        await EventAsync(_olim, AttendanceType.In, At(12, 7, 30)); // bugun ichkarida
        await EventAsync(_sardor, AttendanceType.In, At(5, 8, 20)); // jadvalli, 20 daq kech
        await EventAsync(_sardor, AttendanceType.Out, At(5, 17));
    }

    public async Task DisposeAsync()
    {
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
    }

    private Task EventAsync(Guid employee, AttendanceType type, DateTimeOffset at, string? note = "qo'lda") =>
        _other.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(employee, type, at, note));

    private async Task<OylikApi> ApiAsync(string login, string password, string device)
    {
        var settings = ServerSettings.Create(null, "https://oylik.example", _apiKey, Guid.NewGuid(), deviceName: device);
        var api = new OylikApi(settings, _server.Clock, _ => _server.CreateClient(), _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        await api.LoginAsync(login, password);
        return api;
    }

    private async Task UserAsync(string login, UserRole role) =>
        await _other.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest(login, login, role, "1234-5678"));

    private async Task<AttendancePageViewModel> PageAsync(string login = "admin", UserRole role = UserRole.Admin)
    {
        var api = await ApiAsync(login, login == "admin" ? _password : "1234-5678", "pc-" + login);
        var vm = new AttendancePageViewModel(api, role, () => _dialogs, () => new DateOnly(2026, 1, 1), Uz);
        await vm.LoadAsync();
        return vm;
    }

    private static AttendanceCellV2 Cell(AttendancePageViewModel vm, Guid employee, int day) =>
        vm.RowOf(employee)!.Cells.Single(c => c.Date == new DateOnly(2026, 10, day));

    [AvaloniaFact]
    public async Task Month_grid_shows_server_statuses_marks_and_totals()
    {
        var vm = await PageAsync();
        vm.Error.Should().BeNull();
        vm.Month.Should().Be(new Core.Domain.MonthKey(2026, 10), "oy — server «bugun»i bo'yicha, mashina soatidan emas");
        vm.DayHeaders.Should().HaveCount(31);
        vm.Rows.Select(r => r.Name).Should().Equal("Олим ака", "Санжар", "Сардор");
        vm.HasEvents.Should().BeTrue();
        vm.HasScheduleRows.Should().BeTrue();

        Cell(vm, _olim, 5).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Full && c.Text == "9" && c.HasManual);
        Cell(vm, _olim, 6).Day.Status.Should().Be(DayStatus.Missing);
        Cell(vm, _olim, 7).Day.Status.Should().Be(DayStatus.Partial);
        Cell(vm, _olim, 9).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.OpenNoOut && c.Text == "?");
        Cell(vm, _olim, 12).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Inside && c.Text.EndsWith('•'));
        Cell(vm, _olim, 5).Tip.Should().Contain(Strings.CellHasManual);
        Cell(vm, _sanjar, 5).Text.Should().BeEmpty();

        var late = Cell(vm, _sardor, 5);
        late.Day.LateMinutes.Should().Be(20);
        late.Foreground.Should().BeSameAs(ViewModels.AttendanceBrushes.OpenText, "«kech» belgisi");
        late.Tip.Should().Contain(Strings.StatusLateMark(20)).And.Contain(Strings.PlanRange("08:00–17:00"));
        Cell(vm, _sardor, 11).Day.Status.Should().Be(DayStatus.Off, "yakshanba — dam");
        foreach (var d in new[] { 6, 7, 8, 9, 10 })
            Cell(vm, _sardor, d).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Missing && c.Background == ViewModels.AttendanceBrushes.Short, $"{d}-kun: jadvalli, kelmagan");

        var olim = vm.RowOf(_olim)!;
        olim.DaysText.Should().Be("3", "server: tugallangan kunlar (bugun ichkarida va ochiq juftlik — hali emas)");
        olim.HoursText.Should().Be("17", "9 + 3 + 5 (ochiq juftliklar hisobga olinmaydi)");

        vm.TodayPanel.InsideCount.Should().Be(1);
        vm.TodayPanel.InsideNames.Should().Be("Олим ака 07:30");
        vm.TodayPanel.Title.Should().Be(Strings.TodayTitle(new DateOnly(2026, 10, 12)));
        (vm.LegendDoneGreen, vm.LegendDoneYellow, vm.LegendDoneRed).Should().Be(("≥ 95%", "≥ 75%", "< 75%"), "H12 foizlari — serverdan");
    }

    [AvaloniaFact]
    public async Task Legend_percents_come_from_server_settings()
    {
        var settings = await _other.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
        await _other.PutAsync<SettingsDto>(ApiV2.Routes.Settings, new UpdateSettingsRequest(
            Policy: settings.Policy with { GreenPercent = 90, YellowPercent = 60 }, RowVersion: settings.RowVersion));
        var vm = await PageAsync();
        (vm.LegendDoneGreen, vm.LegendDoneYellow, vm.LegendDoneRed).Should().Be(("≥ 90%", "≥ 60%", "< 60%"));
    }

    [AvaloniaFact]
    public async Task Late_name_mark_and_today_panel_follow_the_server_clock()
    {
        _server.Clock.Now = At(12, 8, 40);
        var vm = await PageAsync();
        var sardor = vm.RowOf(_sardor)!;
        Cell(vm, _sardor, 12).Day.Status.Should().Be(DayStatus.Late);
        sardor.NameBackground.Should().BeSameAs(ViewModels.AttendanceBrushes.NameLate);
        sardor.NameTip.Should().Contain(Strings.StatusLate(40));
        vm.TodayPanel.LateCount.Should().Be(1);
        vm.TodayPanel.LateNames.Should().Be($"Сардор (40 {Strings.MinutesShort})");
    }

    [AvaloniaFact]
    public async Task Day_detail_lists_events_with_source_and_pairs_and_void_requires_reason()
    {
        var vm = await PageAsync();
        await vm.SelectAsync(_olim, new DateOnly(2026, 10, 5));
        vm.HasSelection.Should().BeTrue();
        vm.DayEvents.Select(e => (e.Time, e.TypeText, e.Source)).Should().Equal(
            ("08:00", Strings.EventIn, Strings.ManualSource), ("17:00", Strings.EventOut, Strings.ManualSource));
        vm.DayPairs.Should().Be($"08:00–17:00 ({Strings.HoursMinutes(540)})");
        vm.DayEvents.Should().OnlyContain(e => e.CanVoid);

        _dialogs.Prompts.Enqueue("  "); // sabab bo'sh — hech narsa
        await vm.DayEvents[1].VoidCommand.ExecuteAsync(null);
        vm.DayEvents.Should().OnlyContain(e => !e.IsVoided);
        vm.Error.Should().BeNull("bo'sh sabab serverga yuborilmaydi");

        _dialogs.Prompts.Enqueue("xato kiritilgan");
        await vm.DayEvents[1].VoidCommand.ExecuteAsync(null);
        await vm.WhenDetailAsync;
        vm.Error.Should().BeNull();
        vm.DayEvents[1].Should().Match<DayEventV2>(e => e.IsVoided && !e.CanVoid && e.Note == Strings.VoidedBecause("xato kiritilgan"));
        vm.Selected!.Date.Should().Be(new DateOnly(2026, 10, 5), "tanlov saqlanadi");
        Cell(vm, _olim, 5).Should().Match<AttendanceCellV2>(c => c.HasVoided && c.Day.Status == DayStatus.OpenNoOut, "Ketdi bekor — juftsiz");
    }

    [AvaloniaFact]
    public async Task Add_event_form_writes_a_manual_event()
    {
        var vm = await PageAsync();
        await vm.SelectAsync(_sanjar, new DateOnly(2026, 10, 8));
        vm.CanAdd.Should().BeTrue();
        vm.StartAddCommand.Execute(null);
        (vm.IsAdding, vm.AddIsIn, vm.AddTime).Should().Be((true, true, "08:00"));
        vm.AddTime = "8:61"; // TimeInput: noto'g'ri vaqt — xato matni (avval FormatException otardi: "H" standart format)
        await vm.SaveAddAsync();
        vm.AddError.Should().Be(Strings.InvalidTime);

        vm.AddTime = "9:15";
        vm.AddNote = "kartasini unutdi";
        await vm.SaveAddAsync();
        await vm.WhenDetailAsync;
        vm.IsAdding.Should().BeFalse();
        vm.DayEvents.Should().ContainSingle().Which.Should().Match<DayEventV2>(e => e.Time == "09:15" && e.Event.Note == "kartasini unutdi" && e.Event.IsManual);
        Cell(vm, _sanjar, 8).Day.Status.Should().Be(DayStatus.OpenNoOut);

        vm.StartAddCommand.Execute(null);
        (vm.AddIsIn, vm.AddTime).Should().Be((false, "18:00"), "Keldi bor — Ketdi taklifi");
    }

    /// <summary>
    /// B4 (3a): qo'lda voqea va tasdiqlash — javob yo'qolsa qayta urinish o'sha Id bilan, server bir marta yozadi. Javobsiz urinishdan keyin
    /// vaqt o'zgartirilsa — ID_CONFLICT matni, kun yangilanadi; keyingi saqlash — yangi voqea.
    /// </summary>
    [AvaloniaFact]
    public async Task Lost_manual_event_and_confirm_responses_are_retried_with_the_same_id_and_saved_once()
    {
        var lossy = new LostResponseApi(await ApiAsync("admin", _password, "pc-lossy"));
        var vm = new AttendancePageViewModel(lossy, UserRole.Admin, () => _dialogs, () => new DateOnly(2026, 1, 1), Uz);
        await vm.LoadAsync();
        Guid IdOf(int i) => ((CreateManualEventRequest)lossy.Posts[i].Body!).Id ?? Guid.Empty;
        bool Events(string path) => path == ApiV2.Routes.AttendanceEvents;

        await vm.SelectAsync(_sanjar, new DateOnly(2026, 10, 8));
        vm.StartAddCommand.Execute(null);
        vm.AddTime = "9:15";
        lossy.LoseNext = Events;
        await vm.SaveAddAsync();
        vm.IsAdding.Should().BeTrue("javob kelmadi — forma ochiq");
        await vm.SaveAddAsync();
        await vm.WhenDetailAsync;
        vm.IsAdding.Should().BeFalse();
        vm.DayEvents.Should().ContainSingle("server bir marta yozdi");
        IdOf(0).Should().NotBeEmpty().And.Be(IdOf(1));

        vm.StartAddCommand.Execute(null); // Ketdi
        vm.AddTime = "18:00";
        lossy.LoseNext = Events;
        await vm.SaveAddAsync(); // saqlandi, javob yo'q
        IdOf(2).Should().NotBe(IdOf(0), "yangi forma — yangi Id");
        vm.AddTime = "18:30";
        await vm.SaveAddAsync(); // o'sha Id, boshqa vaqt
        await vm.WhenDetailAsync;
        vm.AddError.Should().Be(Strings.IdConflict);
        vm.DayEvents.Select(e => e.Time).Should().Equal("09:15", "18:00");
        await vm.SaveAddAsync();
        await vm.WhenDetailAsync;
        vm.AddError.Should().BeNull();
        IdOf(4).Should().NotBe(IdOf(3));
        vm.DayEvents.Select(e => e.Time).Should().Equal("09:15", "18:00", "18:30");

        // Tasdiqlash ro'yxati: Олим ака, 9-oktabr — Ketdi yo'q
        var item = vm.Pending.Single(p => p.Pending.EmployeeId == _olim && p.Date == new DateOnly(2026, 10, 9));
        lossy.LoseNext = Events;
        await vm.ResolvePendingAsync(item);
        vm.Pending.Should().Contain(item, "javob kelmadi — ro'yxat o'zgarmadi");
        await vm.ResolvePendingAsync(item);
        vm.Error.Should().BeNull();
        vm.Pending.Should().NotContain(p => p.Pending.EmployeeId == _olim && p.Date == new DateOnly(2026, 10, 9));
        IdOf(5).Should().Be(item.RequestId).And.Be(IdOf(6));
        (await _other.GetAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={_olim}&date=2026-10-09")).Events
            .Should().HaveCount(2, "Keldi + bitta Ketdi");
    }

    [AvaloniaFact]
    public async Task Pending_list_confirms_with_suggested_time_and_keeps_typed_time_on_nudge()
    {
        var vm = await PageAsync();
        vm.Pending.Should().ContainSingle();
        var item = vm.Pending[0];
        (item.Name, item.IsOpenIn, item.Time, item.InputLabel).Should().Be(("Олим ака", true, "18:00", Strings.EventOut));
        vm.PendingTitle.Should().Be(Strings.IssuesTitle(1));

        item.Time = "17:30";
        await EventAsync(_sanjar, AttendanceType.In, At(10, 8)); // boshqa kompyuter — turtki
        await vm.OnNudge(new SyncNudge(SyncTopic.Events));
        vm.Pending.Should().HaveCount(2);
        vm.Pending.Single(p => p.Name == "Олим ака").Time.Should().Be("17:30", "turtki kiritilayotgan vaqtni yo'qotmaydi");

        await vm.ShowPendingAsync(vm.Pending.Single(p => p.Name == "Олим ака"));
        vm.Selected!.Should().BeSameAs(Cell(vm, _olim, 9));

        await vm.Pending.Single(p => p.Name == "Олим ака").SaveCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        vm.Pending.Should().ContainSingle().Which.Name.Should().Be("Санжар");
        Cell(vm, _olim, 9).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Full && c.Day.WorkedMinutes == 570);

        var sanjar = vm.Pending[0];
        sanjar.Time = "07:00"; // A4: 23 soat — juda uzun; 0.3.5: oraliqdan tashqari — saqlanmaydi
        await sanjar.SaveCommand.ExecuteAsync(null);
        vm.Error.Should().Be(Strings.PendingOutsideWindow(sanjar.WindowRange));
        sanjar.WindowRange.Should().Be("10.10 08:01 – 11.10 00:00");
        vm.Pending.Should().ContainSingle();
    }

    /// <summary>
    /// 0.3.5: kartada server oralig'i (3 tilda), taklif yo'q — vaqt bo'sh; oraliqdan tashqari vaqt saqlanmaydi; oraliq yo'q — kiritish va saqlash
    /// o'chiq; boshqa kompyuterda hal qilingan (409 ALREADY_RESOLVED) — xato emas, ro'yxat yangilanadi.
    /// </summary>
    [AvaloniaFact]
    public async Task Pending_card_shows_the_window_and_never_saves_outside_it()
    {
        static DateTimeOffset T(int day, int h, int m, int s) => new(2026, 10, day, h, m, s, TimeSpan.FromHours(5));
        await EventAsync(_sanjar, AttendanceType.In, T(7, 7, 47, 49));
        await EventAsync(_sanjar, AttendanceType.In, T(7, 7, 47, 59)); // oldingi Keldi uchun oraliq yo'q
        await EventAsync(_sanjar, AttendanceType.In, T(8, 11, 14, 11));
        await EventAsync(_sanjar, AttendanceType.Out, T(8, 11, 15, 20));
        await EventAsync(_sanjar, AttendanceType.Out, T(8, 14, 37, 36)); // yetim
        var vm = await PageAsync();
        async Task<int> EventsOn(int day) =>
            (await _other.GetAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={_sanjar}&date=2026-10-{day:00}")).Events.Count;

        var orphan = vm.Pending.Single(p => p.Pending.EmployeeId == _sanjar && !p.IsOpenIn);
        (orphan.Time, orphan.HasWindow, orphan.WindowRange, orphan.WindowText).Should().Be(("", true, "11:16 – 14:37", "11:16 – 14:37 oralig'ida"));
        try
        {
            Strings.SetLanguage(UiLanguage.Ru);
            orphan.WindowText.Should().Be("в интервале 11:16 – 14:37");
            Strings.SetLanguage(UiLanguage.UzCyrl);
            orphan.WindowText.Should().Be("11:16 – 14:37" + UzCyrillic.FromLatin(" oralig'ida"));
            Strings.PendingNoWindow.Should().Be(UzCyrillic.FromLatin("Oraliq yo'q — ortiqcha voqeani bekor qiling"));
        }
        finally
        {
            Strings.SetLanguage(UiLanguage.UzLatn);
        }

        foreach (var time in new[] { "08:00", "11:15", "14:38" })
        {
            orphan.Time = time;
            await orphan.SaveCommand.ExecuteAsync(null);
            vm.Error.Should().Be(Strings.PendingOutsideWindow("11:16 – 14:37"), time);
        }
        orphan.Time = "25:00";
        await orphan.SaveCommand.ExecuteAsync(null);
        vm.Error.Should().Be(Strings.InvalidTime);
        (await EventsOn(8)).Should().Be(3, "oraliqdan tashqari — serverga yuborilmadi");

        var empty = vm.Pending.Single(p => p.Pending.Event.OccurredAt == T(7, 7, 47, 49));
        (empty.HasWindow, empty.Time, empty.WindowText, empty.SaveCommand.CanExecute(null)).Should().Be((false, "", Strings.PendingNoWindow, false));
        await vm.ResolvePendingAsync(empty);
        vm.Error.Should().Be(Strings.PendingNoWindow);
        (await EventsOn(7)).Should().Be(2);

        orphan.Time = "11:16"; // chegara kiradi
        await orphan.SaveCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        vm.Pending.Should().NotContain(p => p.Pending.Event.Id == orphan.Pending.Event.Id);
        vm.Pending.Where(p => p.Pending.EmployeeId == _sanjar).Should().HaveCount(2, "yangi juftsiz voqea paydo bo'lmadi");
        (await _other.GetAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={_sanjar}&date=2026-10-08")).Pairs.Should().HaveCount(2);

        // Boshqa kompyuter allaqachon yopgan — 409 ALREADY_RESOLVED: xato emas, ro'yxat yangilanadi, ikkinchi Ketdi yozilmaydi
        var olim = vm.Pending.Single(p => p.Pending.EmployeeId == _olim);
        olim.Time.Should().Be("18:00", "taklif oraliq ichida");
        await _other.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(_olim, AttendanceType.Out, At(9, 17), "boshqa joyda", Guid.NewGuid(), olim.Pending.Event.Id));
        await vm.ResolvePendingAsync(olim);
        vm.Error.Should().BeNull();
        vm.Pending.Should().NotContain(p => p.Pending.EmployeeId == _olim);
        (await _other.GetAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={_olim}&date=2026-10-09")).Events.Should().HaveCount(2);
    }

    [AvaloniaFact]
    public async Task Schedule_cell_menu_sets_off_other_time_excused_and_clears_with_required_note()
    {
        var vm = await PageAsync();
        var day = Cell(vm, _sardor, 14);
        day.IsSchedule.Should().BeTrue();
        var menu = AttendancePage.BuildMenu(vm, day)!;
        menu.Items.OfType<MenuItem>().Select(i => i.Header).Should().Equal(
            new[] { Strings.MenuDayOff, Strings.MenuOtherTime, Strings.MenuExcusedPaid, Strings.MenuExcusedUnpaid }, "istisno yo'q — «olib tashlash» ko'rinmaydi");
        AttendancePage.BuildMenu(vm, Cell(vm, _olim, 14))!.Items.OfType<MenuItem>().Single().IsEnabled.Should().BeFalse("faqat jadvalli");

        _dialogs.Prompts.Enqueue(null); // bekor
        await vm.SetDayOffAsync(day);
        Cell(vm, _sardor, 14).Day.Status.Should().NotBe(DayStatus.Off);

        _dialogs.Prompts.Enqueue("to'y");
        await vm.SetDayOffAsync(Cell(vm, _sardor, 14));
        vm.Error.Should().BeNull();
        Cell(vm, _sardor, 14).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Off && c.Day.HasOverride);
        AttendancePage.BuildMenu(vm, Cell(vm, _sardor, 14))!.Items.OfType<MenuItem>().Last().Header.Should().Be(Strings.MenuRemoveOverride);

        _dialogs.Prompts.Enqueue("xato");
        await vm.ClearDayAsync(Cell(vm, _sardor, 14));
        Cell(vm, _sardor, 14).Day.Status.Should().NotBe(DayStatus.Off);

        _dialogs.Prompts.Enqueue("kasal");
        await vm.SetExcusedAsync(Cell(vm, _sardor, 15), paid: true);
        Cell(vm, _sardor, 15).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Excused && c.Text == Strings.ExcusedMark(Core.Domain.ExcusedKind.Paid)
                                                                     && c.Tip!.Contains(Strings.ExcusedTip(true)));
        _dialogs.Prompts.Enqueue("o'z hisobidan");
        await vm.SetExcusedAsync(Cell(vm, _sardor, 17), paid: false);
        Cell(vm, _sardor, 17).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Excused && c.Text == Strings.ExcusedMark(Core.Domain.ExcusedKind.Unpaid)
                                                                     && c.Tip!.Contains(Strings.ExcusedTip(false)));

        _dialogs.Fields.Enqueue(d => [d[0], d[1], d[2], ""]); // izohsiz — rad
        await vm.SetOtherTimeAsync(Cell(vm, _sardor, 16));
        vm.Error.Should().Be(Strings.NoteRequired);
        // standart — reja vaqti; tanaffus bo'sh = jadvaldagidek (B4 2b)
        _dialogs.FieldDefaults.Last().Should().Equal(new[] { "08:00", Strings.HoursMinutes(9 * 60), "", "" });
        _dialogs.Fields.Enqueue(_ => ["14:00", "6:00", "360", "kech smena"]); // tanaffus smenadan uzun emas — rad
        await vm.SetOtherTimeAsync(Cell(vm, _sardor, 16));
        vm.Error.Should().Be(Strings.InvalidBreak);
        _dialogs.Fields.Enqueue(_ => ["14:00", "6:00", "", "kech smena"]);
        await vm.SetOtherTimeAsync(Cell(vm, _sardor, 16));
        vm.Error.Should().BeNull();
        Cell(vm, _sardor, 16).Day.Planned.Should().Be("14:00–20:00");
        Override(16).BreakMinutes.Should().BeNull("bo'sh — server shablon tanaffusini oladi");
        _dialogs.Fields.Enqueue(_ => ["14:00", "6:00", "30", "tanaffus 30"]);
        await vm.SetOtherTimeAsync(Cell(vm, _sardor, 16));
        vm.Error.Should().BeNull();
        Override(16).BreakMinutes.Should().Be(30);
    }

    [AvaloniaFact]
    public async Task Branch_filter_applies_to_grid_today_and_pending()
    {
        var vm = await PageAsync();
        vm.HasBranches.Should().BeTrue();
        vm.BranchFilter = vm.BranchFilters.Single(b => b.Name == "1-tarmoq");
        vm.Rows.Select(r => r.Name).Should().Equal("Олим ака");
        vm.Pending.Should().ContainSingle();
        vm.TodayPanel.InsideCount.Should().Be(1);
        vm.BranchFilter = vm.BranchFilters.Last(); // belgilanmagan
        vm.Rows.Select(r => r.Name).Should().Equal("Санжар", "Сардор");
        vm.Pending.Should().BeEmpty();
        vm.TodayPanel.InsideCount.Should().Be(0);
        vm.SearchText = "сар";
        vm.Rows.Select(r => r.Name).Should().Equal("Сардор");
    }

    [AvaloniaFact]
    public async Task Nudge_updates_cells_in_place_and_keeps_selection()
    {
        var vm = await PageAsync();
        var row = vm.RowOf(_sanjar)!;
        await vm.SelectAsync(_sanjar, new DateOnly(2026, 10, 7));
        await EventAsync(_sanjar, AttendanceType.In, At(7, 8));
        await EventAsync(_sanjar, AttendanceType.Out, At(7, 16));
        await vm.OnNudge(new SyncNudge(SyncTopic.Events));
        vm.RowOf(_sanjar).Should().BeSameAs(row, "qator obyekti qayta ishlatiladi (aylantirish joyi)");
        Cell(vm, _sanjar, 7).Should().Match<AttendanceCellV2>(c => c.Day.Status == DayStatus.Full && c.IsSelected);
        vm.Selected.Should().BeSameAs(Cell(vm, _sanjar, 7));
        await vm.WhenDetailAsync;
        vm.DayEvents.Should().HaveCount(2);
        await vm.OnNudge(new SyncNudge(SyncTopic.Payroll));
        vm.Selected.Should().BeSameAs(Cell(vm, _sanjar, 7), "Payroll turtkisi — davomat qayta o'qilmaydi");
    }

    [AvaloniaFact]
    public async Task Rahbar_sees_grid_today_and_detail_read_only()
    {
        await UserAsync("rahbar", UserRole.Rahbar);
        var vm = await PageAsync("rahbar", UserRole.Rahbar);
        vm.Error.Should().BeNull("tasdiqlash ro'yxati Rahbar'ga so'ralmaydi (server yopiq)");
        vm.Rows.Should().HaveCount(3);
        vm.Pending.Should().BeEmpty();
        vm.TodayPanel.InsideCount.Should().Be(1);
        await vm.SelectAsync(_olim, new DateOnly(2026, 10, 5));
        vm.DayEvents.Should().HaveCount(2).And.OnlyContain(e => !e.CanVoid);
        vm.CanAdd.Should().BeFalse();
        AttendancePage.BuildMenu(vm, Cell(vm, _sardor, 14)).Should().BeNull();
        _dialogs.Prompts.Enqueue("x");
        await vm.SetDayOffAsync(Cell(vm, _sardor, 14));
        Cell(vm, _sardor, 14).Day.Status.Should().NotBe(DayStatus.Off);
        _dialogs.Prompts.Should().ContainSingle("so'ralmadi ham");
    }

    [AvaloniaFact]
    public async Task Qorovul_today_page_reads_only_today()
    {
        await UserAsync("qorovul", UserRole.Qorovul);
        var api = await ApiAsync("qorovul", "1234-5678", "post");
        var today = new TodayPanelViewModel(api, Uz);
        await today.LoadAsync();
        today.Error.Should().BeNull();
        (today.InsideCount, today.InsideNames).Should().Be((1, "Олим ака 07:30"));
        today.AbsentNames.Should().Be("Санжар", "jadvalsiz, kelmagan (Сардор — smena hali boshlanmagan)");
        await EventAsync(_sanjar, AttendanceType.In, At(12, 7, 50));
        await today.OnNudge(new SyncNudge(SyncTopic.Events));
        today.InsideNames.Should().Be("Олим ака 07:30, Санжар 07:50");
        today.Dispose();
    }

    [Theory]
    [InlineData("8", true, 8, 0)]
    [InlineData("08:30", true, 8, 30)]
    [InlineData("8.05", true, 8, 5)]
    [InlineData("8:61", false, 0, 0)]
    [InlineData("25", false, 0, 0)]
    [InlineData("abc", false, 0, 0)]
    public void Time_input_rejects_bad_text_without_throwing(string text, bool ok, int hour, int minute)
    {
        (ViewModels.TimeInput.TryParseTime(text, out var t) ? t : (TimeOnly?)null).Should().Be(ok ? new TimeOnly(hour, minute) : null);
    }

    [AvaloniaFact]
    public async Task Planned_text_parses_into_other_time_defaults()
    {
        AttendancePageViewModel.ParsePlanned("20:00–08:00").Should().Be(("20:00", 12 * 60), "tungi smena");
        AttendancePageViewModel.ParsePlanned("08:00–08:00").Should().Be(("08:00", 24 * 60), "sutkalik");
        AttendancePageViewModel.ParsePlanned(null).Should().Be(("08:00", 9 * 60));
        await Task.CompletedTask;
    }
}

/// <summary>
/// B2.3 «kesilmaydi»: 56 xodim × 31 kun, eng uzun manba (eshik nomi 40 belgi), eng uzun ism — 3 tilda, 1536; sarlavha qatori 31 kun,
/// kataklar matni sig'adi, manba «…» bilan (ToolTip), «Bekor qilish» doim ko'rinadi.
/// </summary>
public sealed class V2AttendanceLayoutTests : IDisposable
{
    private Window? _window;

    public void Dispose()
    {
        _window?.Close();
        Strings.SetLanguage(UiLanguage.UzLatn);
    }

    private static readonly DateOnly First = new(2026, 10, 1);
    private const string LongDoor = "Terminal DS-K1T343MX · Asosiy kirish eshigi";

    [AvaloniaTheory]
    [InlineData("uz-Latn")]
    [InlineData("uz-Cyrl")]
    [InlineData("ru")]
    public async Task Fifty_six_employees_by_31_days_fit(string lang)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        var statuses = new[] { DayStatus.Full, DayStatus.Partial, DayStatus.Missing, DayStatus.OpenNoOut, DayStatus.Inside, DayStatus.Late, DayStatus.Excused, DayStatus.Off, DayStatus.NotStarted, DayStatus.None };
        var employees = Enumerable.Range(1, 56).Select(i => new AttendanceEmployeeDto(Guid.NewGuid(),
            i == 1 ? new string('Ш', 40) + " " + new string('Ж', 40) : $"Xodim {i:00}", i.ToString(), i % 4 == 0 ? CalcMode.Schedule : CalcMode.Daily, null,
            [.. Enumerable.Range(0, 31).Select(d => new AttendanceDayDto(First.AddDays(d), statuses[(i + d) % statuses.Length],
                (i + d) % 3 == 0 ? 23 * 60 + 59 : 9 * 60 + 43, (i + d) % 5 == 0 ? 125 : null, "20:00–08:00", d % 4 == 0, d % 7 == 0, d % 2 == 0 ? false : true, d % 3 == 0))], // S− — eng keng belgi
            31, 31 * (23 * 60 + 59))).ToList();
        var e1 = employees[0].EmployeeId;
        var api = new FakeApi(new AttendanceMonthDto(2026, 10, First, new DateOnly(2026, 10, 31), employees),
            new DayDetailDto(e1, First, [
                new EventV2Dto(Guid.NewGuid(), AttendanceType.In, new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.FromHours(5)), LongDoor, Guid.NewGuid(), false, null, false, null, true),
                new EventV2Dto(Guid.NewGuid(), AttendanceType.Out, new DateTimeOffset(2026, 10, 2, 8, 0, 0, TimeSpan.FromHours(5)), LongDoor, Guid.NewGuid(), false, new string('и', 200), false, null, false),
            ], [new PairDto(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.FromHours(5)), new DateTimeOffset(2026, 10, 2, 8, 0, 0, TimeSpan.FromHours(5)), 1440, false)], 1440),
            [
                new PendingEventDto(new EventV2Dto(Guid.NewGuid(), AttendanceType.In, new DateTimeOffset(2026, 10, 9, 8, 0, 0, TimeSpan.FromHours(5)), LongDoor, null, true, null, false, null, false),
                    e1, employees[0].FullName, PendingKind.OpenNoOut, null, new DateTimeOffset(2026, 10, 9, 23, 51, 0, TimeSpan.FromHours(5)),
                    new DateTimeOffset(2026, 10, 10, 15, 50, 0, TimeSpan.FromHours(5))), // ikki kunli oraliq — eng uzun matn
                new PendingEventDto(new EventV2Dto(Guid.NewGuid(), AttendanceType.In, new DateTimeOffset(2026, 10, 9, 7, 47, 49, TimeSpan.FromHours(5)), LongDoor, null, false, null, false, null, false),
                    e1, employees[0].FullName, PendingKind.OpenNoOut, null), // oraliq yo'q
            ]);
        var vm = new AttendancePageViewModel(api, UserRole.Admin, () => null, () => First, V2AttendanceTests.Uz);
        await vm.LoadAsync();
        vm.Error.Should().BeNull();
        await vm.SelectAsync(e1, First);

        var page = new AttendancePage { DataContext = vm };
        _window = new Window { Content = new Border { Margin = new Thickness(232, 0, 0, 0), Child = page }, Width = 1536, Height = 792 };
        _window.Show();
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
        }

        var headers = page.GetVisualDescendants().OfType<Border>().Where(b => b.DataContext is ViewModels.AttendanceDayHeader && b.Width == 30).ToList();
        headers.Should().HaveCount(31, "sarlavha qatori — 31 kun");
        headers.Should().OnlyContain(h => h.Bounds.Width == 30);

        var cells = page.GetVisualDescendants().OfType<Border>().Where(b => b.DataContext is AttendanceCellV2 && b.Classes.Contains("cell")).ToList();
        cells.Should().HaveCountGreaterThan(31 * 5, "jadval chizildi");
        foreach (var cell in cells)
        {
            var tb = cell.GetVisualDescendants().OfType<TextBlock>().First();
            Measure.TextWidth(tb.Text ?? "", tb.FontSize, tb.FontWeight).Should().BeLessThanOrEqualTo(cell.Bounds.Width - 2, $"{lang}: katak «{tb.Text}»");
        }
        foreach (var tb in page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("rowname")))
            tb.TextTrimming.Should().NotBe(TextTrimming.None);

        // 0.3.5: Tasdiqlash kartasi — oraliq matni (yoki «Oraliq yo'q») to'liq ko'rinadi, o'raladi
        var windows = page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "PendingWindow").ToList();
        windows.Select(t => t.Text).Should().Equal(Strings.PendingWindow("09.10 23:51 – 10.10 15:50"), Strings.PendingNoWindow);
        windows.Should().OnlyContain(t => t.IsEffectivelyVisible && t.TextWrapping == TextWrapping.Wrap && t.Bounds.Width > 0);
        foreach (var tb in windows)
        {
            tb.Measure(new Size(tb.Bounds.Width, double.PositiveInfinity));
            tb.DesiredSize.Height.Should().BeLessThanOrEqualTo(tb.Bounds.Height + 0.5, $"{lang}: «{tb.Text}» kesilmaydi");
        }

        // Kun tafsiloti: manba «…» bilan, «Bekor qilish» va «soat farqi» belgisi ko'rinadi (qoplanmaydi)
        var source = page.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "EventSource");
        source.TextTrimming.Should().NotBe(TextTrimming.None);
        source.Bounds.Width.Should().BeLessThan(Measure.TextWidth(LongDoor, source.FontSize, source.FontWeight), "uzun eshik nomi qisqargan");
        ToolTip.GetTip(source).Should().Be(LongDoor);
        foreach (var button in page.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "VoidEventButton"))
        {
            var row = (Control)button.Parent!;
            button.Bounds.Right.Should().BeLessThanOrEqualTo(row.Bounds.Width + 0.5, $"{lang}: «Bekor qilish» qatorda");
            Measure.Required(button).Should().BeLessThanOrEqualTo(button.Bounds.Width + 0.5, $"{lang}: «{button.Content}»");
        }

        // Sarlavhalar, legenda, panel matnlari (o'ralmaydigan, qisqarmaydigan) — sig'adi
        foreach (var tb in page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.TextWrapping == TextWrapping.NoWrap
                     && t.TextTrimming == TextTrimming.None && !string.IsNullOrEmpty(t.Text) && t.FindAncestorOfType<WrapPanel>() is null
                     && t.FindAncestorOfType<Viewbox>() is null))
        {
            if (IsSkipped(tb))
                continue;
            Measure.TextWidth(tb.Text!, tb.FontSize, tb.FontWeight).Should().BeLessThanOrEqualTo(tb.Bounds.Width + 0.5, $"{lang}: «{tb.Text}»");
        }
    }

    /// <summary>Mazmunga qarab o'lchanadigan matnlar (Auto ustun/StackPanel ichida — kesilmaydi, kengayadi).</summary>
    private static bool IsSkipped(TextBlock tb) =>
        tb.Parent is StackPanel { Orientation: Avalonia.Layout.Orientation.Horizontal } || tb.Bounds.Width == 0
        || tb.FindAncestorOfType<Border>() is { } b && b.Classes.Contains("cell"); // kataklar yuqorida tekshirildi

    private sealed class FakeApi(AttendanceMonthDto month, DayDetailDto day, List<PendingEventDto> pending) : IOylikApi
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
                ApiV2.Routes.Branches => new List<BranchDto>(),
                ApiV2.Routes.AttendancePending => pending,
                ApiV2.Routes.AttendanceToday => new TodayDto(new DateTimeOffset(2026, 10, 13, 10, 0, 0, TimeSpan.FromHours(5)),
                    [new TodayEmployeeDto(month.Employees[0].EmployeeId, month.Employees[0].FullName, new DateTimeOffset(2026, 10, 13, 8, 0, 0, TimeSpan.FromHours(5)), 125, "08:00–17:00")], [], [], []),
                _ when path.StartsWith(ApiV2.Routes.AttendanceDay) => day,
                _ when path.StartsWith(ApiV2.Routes.Attendance) => month,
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
