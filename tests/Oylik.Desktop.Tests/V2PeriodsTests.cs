using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.Tests;

/// <summary>B2.4: Oylar ekrani serverga qarshi — ro'yxat xulosasi, R5 (yangi oy), R6/R6.5 (yopish, tartib), H11 ogohlantirishi, R8 zanjiri, rollar.</summary>
public sealed class V2PeriodsTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo Uz = TimeZoneInfo.CreateCustomTimeZone("UZ+5", TimeSpan.FromHours(5), "UZ+5", "UZ+5");
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly List<ShellViewModel> _shells = [];
    private readonly ScriptedDialogs _dialogs = new();
    private string _apiKey = "";
    private string _password = "";
    private OylikApi _other = null!;
    private Guid _october;

    public async Task InitializeAsync()
    {
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _other = await ApiAsync("admin", _password, "other-pc");
        await _other.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Олим ака", 6_000_000, 200_000, 10, Advance: 500_000),
            new ImportRowDto("Санжар", 5_200_000, 200_000, 2),
        ]));
        _october = (await _other.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single().Id;
        await _other.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("buxgalter", "Санжар", UserRole.Buxgalter, "1234-5678"));
        await _other.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234-5678"));
    }

    public async Task DisposeAsync()
    {
        foreach (var s in _shells)
            s.Dispose();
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

    private async Task<(PeriodsPageViewModel Vm, List<Guid> Opened, List<V2Page> Navigated)> PageAsync(string login = "admin", UserRole role = UserRole.Admin)
    {
        var api = await ApiAsync(login, login == "admin" ? _password : "1234-5678", "pc-" + login);
        var opened = new List<Guid>();
        var navigated = new List<V2Page>();
        var vm = new PeriodsPageViewModel(api, role, () => _dialogs, opened.Add, navigated.Add, Uz);
        await vm.LoadAsync();
        return (vm, opened, navigated);
    }

    [AvaloniaFact]
    public async Task List_shows_server_summary_and_new_month_waits_for_the_open_one()
    {
        var (vm, opened, _) = await PageAsync();
        vm.Error.Should().BeNull();
        var oct = vm.Items.Should().ContainSingle().Subject;
        (oct.Month, oct.Status, oct.Count, oct.ClosedAt).Should().Be((Strings.Month(new MonthKey(2026, 10)), Strings.Open, "2", "—"));
        oct.Total.Should().Be(NumberText.Money(2_400_000));
        oct.Advance.Should().Be(NumberText.Money(500_000));
        oct.Remainder.Should().Be(NumberText.Money(1_900_000));
        vm.Selected.Should().BeSameAs(oct);

        // R5: ochiq oy bor — «Yangi oy» o'chiq, sababi ToolTip'da
        vm.NewPeriodText.Should().Be($"{Strings.NewPeriod} — {Strings.Month(new MonthKey(2026, 11))}");
        vm.CanNewPeriod.Should().BeFalse();
        vm.NewPeriodCommand.CanExecute(null).Should().BeFalse();
        vm.NewPeriodTip.Should().Be(Strings.OpenPeriodFirst(new MonthKey(2026, 10)));

        vm.OpenCommand.Execute(null);
        opened.Should().Equal(_october);
    }

    [AvaloniaFact]
    public async Task Close_confirms_then_new_month_opens_next()
    {
        var (vm, _, _) = await PageAsync();
        _dialogs.Confirm = false;
        await vm.CloseAsync();
        vm.Items.Single().IsOpen.Should().BeTrue("tasdiqlanmadi");
        _dialogs.Messages.Last().Should().Be(Strings.ConfirmCloseV2(Strings.Month(new MonthKey(2026, 10)), 0));

        _dialogs.Confirm = true;
        await vm.CloseAsync();
        vm.Error.Should().BeNull();
        var oct = vm.Items.Single();
        (oct.IsClosed, oct.Status).Should().Be((true, Strings.Closed));
        oct.ClosedAt.Should().Be(TimeZoneInfo.ConvertTime(_server.Clock.Now, Uz).ToString("dd.MM.yyyy HH:mm"));
        (vm.CanNewPeriod, vm.NewPeriodTip, vm.CanCloseSelected, vm.CanReopenSelected).Should().Be((true, null, false, true));

        await vm.NewPeriodAsync();
        vm.Error.Should().BeNull();
        _dialogs.Messages.Last().Should().Be(Strings.ConfirmNewPeriod(Strings.Month(new MonthKey(2026, 11))));
        vm.Items.Select(i => (i.Dto.Month, i.IsOpen)).Should().Equal((11, true), (10, false));
        vm.Items[0].Advance.Should().Be(NumberText.Money(0));
    }

    [AvaloniaFact]
    public async Task Closing_with_a_debtor_carries_the_debt_into_an_opened_next_month()
    {
        var sanjar = (await _other.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees)).Single(e => e.FullName == "Санжар").Id;
        await _other.PostAsync<AdvanceDto>(ApiV2.Routes.PeriodAdvances(_october), new CreateAdvanceRequest(sanjar, new DateOnly(2026, 10, 5), 1_000_000));
        var (vm, _, _) = await PageAsync();
        vm.Items.Single().Should().Match<PeriodRowV2>(r => r.RemainderNegative == false && r.Remainder == NumberText.Money(900_000));
        await vm.CloseAsync();
        _dialogs.Messages.Last().Should().Be(Strings.ConfirmCloseV2(Strings.Month(new MonthKey(2026, 10)), 1), "qoldig'i manfiy 1 xodim");
        vm.Error.Should().BeNull();
        // R6.2: qarzdor bor — keyingi oy o'zi ochiladi, qarz unda avans
        vm.Items.Select(i => (i.Dto.Month, i.IsOpen)).Should().Equal((11, true), (10, false));
        vm.Items[0].Should().Match<PeriodRowV2>(r => r.Advance == NumberText.Money(600_000) && r.RemainderNegative && r.Remainder == NumberText.Money(-600_000));
        vm.Selected!.Dto.Month.Should().Be(10, "tanlov saqlanadi");
        (vm.CanNewPeriod, vm.NewPeriodTip).Should().Be((false, Strings.OpenPeriodFirst(new MonthKey(2026, 11))));
    }

    [AvaloniaFact]
    public async Task Reopen_lists_later_months_and_close_keeps_order()
    {
        var (vm, _, _) = await PageAsync();
        await vm.CloseAsync();
        await vm.NewPeriodAsync();
        vm.Selected = vm.Items.Single(i => i.Dto.Month == 11);
        await vm.CloseAsync();
        vm.Items.Should().OnlyContain(i => i.IsClosed);

        // R8: oktabr qayta ochilsa — noyabr ham (tasdiqda ro'yxati)
        vm.Selected = vm.Items.Single(i => i.Dto.Month == 10);
        _dialogs.Confirm = false;
        await vm.ReopenAsync();
        _dialogs.Messages.Last().Should().Be(Strings.ConfirmReopen(Strings.Month(new MonthKey(2026, 10)), Strings.Month(new MonthKey(2026, 11))));
        vm.Items.Should().OnlyContain(i => i.IsClosed);
        _dialogs.Confirm = true;
        await vm.ReopenAsync();
        vm.Error.Should().BeNull();
        vm.Items.Should().OnlyContain(i => i.IsOpen);
        vm.Selected!.Dto.Month.Should().Be(10, "tanlov saqlanadi");

        // R6.5: noyabr — oktabr ochiq ekan yopilmaydi
        vm.Selected = vm.Items.Single(i => i.Dto.Month == 11);
        vm.CloseTip.Should().Be(Strings.Domain(new DomainException(DomainError.PreviousPeriodOpen, "", new MonthKey(2026, 10))));
        vm.CanCloseSelected.Should().BeFalse();
        vm.CloseCommand.CanExecute(null).Should().BeFalse();
        vm.Selected = vm.Items.Single(i => i.Dto.Month == 10);
        vm.CloseTip.Should().BeNull();
        vm.CanCloseSelected.Should().BeTrue();
        vm.NewPeriodTip.Should().Be(Strings.OpenPeriodFirst(new MonthKey(2026, 10)), "eng eski ochiq oy");

        // Oxirgi yopiq oy (zanjirsiz) — faqat o'zi
        await vm.CloseAsync();
        vm.Selected = vm.Items.Single(i => i.Dto.Month == 11);
        await vm.CloseAsync();
        vm.Selected = vm.Items.Single(i => i.Dto.Month == 11);
        await vm.ReopenAsync();
        _dialogs.Messages.Last().Should().Be(Strings.ConfirmReopen(Strings.Month(new MonthKey(2026, 11)), ""));
        vm.Items.Select(i => (i.Dto.Month, i.IsOpen)).Should().Equal((11, true), (10, false));
    }

    [AvaloniaFact]
    public async Task Unconfirmed_events_warn_before_closing()
    {
        var olim = (await _other.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees)).Single(e => e.FullName == "Олим ака").Id;
        await _other.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(olim, AttendanceType.In, new DateTimeOffset(2026, 10, 5, 8, 0, 0, TimeSpan.FromHours(5)), "qo'lda"));
        var (vm, _, navigated) = await PageAsync();

        _dialogs.Choices.Enqueue(0); // ro'yxatga o'tish
        await vm.CloseAsync();
        navigated.Should().Equal(V2Page.Attendance);
        vm.Items.Single().IsOpen.Should().BeTrue();
        _dialogs.Messages.Last().Should().Be(Strings.UnconfirmedMessage(1, Strings.Month(new MonthKey(2026, 10))));

        _dialogs.Choices.Enqueue(2); // bekor
        await vm.CloseAsync();
        vm.Items.Single().IsOpen.Should().BeTrue();

        _dialogs.Choices.Enqueue(1); // baribir yopish
        await vm.CloseAsync();
        vm.Error.Should().BeNull();
        vm.Items.Single().IsClosed.Should().BeTrue();
    }

    [AvaloniaTheory]
    [InlineData("buxgalter", UserRole.Buxgalter, true)]
    [InlineData("rahbar", UserRole.Rahbar, false)]
    public async Task Roles_buxgalter_creates_months_only_admin_closes_rahbar_views(string login, UserRole role, bool canEdit)
    {
        var (vm, opened, _) = await PageAsync(login, role);
        vm.Error.Should().BeNull();
        vm.Items.Should().ContainSingle();
        (vm.CanEdit, vm.CanCloseReopen, vm.CanCloseSelected).Should().Be((canEdit, false, false));
        vm.CloseCommand.CanExecute(null).Should().BeFalse();
        await vm.CloseAsync();
        vm.Items.Single().IsOpen.Should().BeTrue();
        _dialogs.Messages.Should().BeEmpty("so'ralmadi ham");
        vm.NewPeriodTip.Should().Be(canEdit ? Strings.OpenPeriodFirst(new MonthKey(2026, 10)) : null);
        vm.OpenCommand.Execute(null);
        opened.Should().ContainSingle().Which.Should().Be(_october, "ko'rish — hammaga");
    }

    [AvaloniaFact]
    public async Task Nudge_from_another_computer_refreshes_the_list()
    {
        var (vm, _, _) = await PageAsync();
        await _other.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(_october), new ClosePeriodRequest(Force: true));
        await vm.OnNudge(new SyncNudge(SyncTopic.Settings));
        vm.Items.Single().IsOpen.Should().BeTrue("Settings turtkisi — oylar qayta o'qilmaydi");
        await vm.OnNudge(new SyncNudge(SyncTopic.Payroll, Id: _october));
        vm.Items.Single().IsClosed.Should().BeTrue();
        vm.CanNewPeriod.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task Open_from_periods_shows_that_month_on_payroll()
    {
        var (vm, _, _) = await PageAsync();
        await vm.CloseAsync();
        await vm.NewPeriodAsync();

        var settings = ServerSettings.Create(null, "https://oylik.example", _apiKey, Guid.NewGuid(), deviceName: "shell");
        var api = new OylikApi(settings, _server.Clock, _ => _server.CreateClient(), _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        var shell = new ShellViewModel(api, settings, null, ui: a => a());
        _shells.Add(shell);
        await shell.StartAsync();
        shell.Login = "admin";
        shell.Password = _password;
        await shell.SignInAsync();
        await shell.FirstLoadAsync(V2Page.Payroll);
        shell.Navigate(V2Page.Periods);
        await shell.FirstLoadAsync(V2Page.Periods);
        var periods = (PeriodsPageViewModel)shell.CurrentPage!;
        periods.Selected = periods.Items.Single(i => i.Dto.Month == 10);
        periods.OpenCommand.Execute(null);
        shell.CurrentPageKind.Should().Be(V2Page.Payroll);
        var payroll = (PayrollPageViewModel)shell.CurrentPage!;
        for (var i = 0; i < 50 && payroll.Period?.Id != _october; i++)
            await Task.Delay(20);
        payroll.Period!.Id.Should().Be(_october, "Oylar ekranidan tanlangan oy");
    }
}

/// <summary>B2.4 «kesilmaydi»: 24 oy, eng katta summalar (2000 xodim × 50 mln), manfiy qoldiq, eng uzun oy nomi — 3 tilda, 1536 kenglikda.</summary>
public sealed class V2PeriodsLayoutTests : IDisposable
{
    private Avalonia.Controls.Window? _window;

    public void Dispose()
    {
        _window?.Close();
        Strings.SetLanguage(UiLanguage.UzLatn);
    }

    [AvaloniaTheory]
    [InlineData("uz-Latn")]
    [InlineData("uz-Cyrl")]
    [InlineData("ru")]
    public async Task Largest_sums_and_headers_fit(string lang)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        var periods = Enumerable.Range(0, 24).Select(i =>
        {
            var key = new MonthKey(2025 + i / 12, i % 12 + 1);
            return new PeriodDto(Guid.NewGuid(), key.Year, key.Month, i == 23 ? PeriodStatus.Open : PeriodStatus.Closed,
                i == 23 ? null : new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.FromHours(5)), "v",
                new PayrollSummaryDto(2000, 99_999_999_999, 99_999_999_999, i % 2 == 0 ? -99_999_999_999 : 99_999_999_999, 62_000m));
        }).ToList();
        var vm = new PeriodsPageViewModel(new FakeApi(periods), UserRole.Admin, () => null, zone: TimeZoneInfo.CreateCustomTimeZone("UZ+5", TimeSpan.FromHours(5), "UZ+5", "UZ+5"));
        await vm.LoadAsync();
        vm.Error.Should().BeNull();
        vm.Items.Should().HaveCount(24);

        var page = new PeriodsPage { DataContext = vm };
        _window = new Avalonia.Controls.Window { Content = new Avalonia.Controls.Border { Margin = new Avalonia.Thickness(232, 0, 0, 0), Child = page }, Width = 1536, Height = 792 };
        _window.Show();
        for (var i = 0; i < 2; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
        }
        var grid = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(page).OfType<Avalonia.Controls.DataGrid>().First();
        grid.Columns.Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(grid.Bounds.Width + 0.5, "gorizontal scroll yo'q");

        var checkedCells = 0;
        foreach (var row in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(grid).OfType<Avalonia.Controls.DataGridRow>().Where(r => r.IsVisible))
            foreach (var column in grid.Columns)
            {
                if (column.GetCellContent(row) is not { } child || Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Avalonia.Controls.DataGridCell>(child) is not { } cell)
                    continue;
                Measure.Required(child).Should().BeLessThanOrEqualTo(cell.Bounds.Width - 1, $"{lang}: «{column.Header}» ustunida «{Measure.Text(child)}»");
                checkedCells++;
            }
        checkedCells.Should().BeGreaterThan(7 * 8, "ko'rinadigan qatorlar tekshirildi");

        foreach (var header in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(grid).OfType<Avalonia.Controls.DataGridColumnHeader>()
                     .Where(h => h.IsVisible && h.Bounds.Width > 0 && h.Content is string))
        {
            var presenter = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(header).OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
            var tb = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(header).OfType<Avalonia.Controls.TextBlock>().First();
            Measure.TextWidth((string)header.Content!, tb.FontSize, tb.FontWeight)
                .Should().BeLessThanOrEqualTo(presenter.Bounds.Width - presenter.Padding.Left - presenter.Padding.Right + 0.5, $"{lang}: sarlavha «{header.Content}»");
        }
    }

    private sealed class FakeApi(List<PeriodDto> periods) : IOylikApi
    {
        public UserSession? Session => null;
        public ApiState State => ApiState.Online;
        public event Action? SessionExpired { add { } remove { } }
        public event Action<ApiState>? StateChanged { add { } remove { } }
        public event Action<SyncNudge>? Nudged { add { } remove { } }
        public event Action<RealtimeState>? RealtimeChanged { add { } remove { } }

        public Task<T> GetAsync<T>(string path, CancellationToken ct = default) =>
            path == ApiV2.Routes.Periods ? Task.FromResult((T)(object)periods) : throw new InvalidOperationException(path);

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
