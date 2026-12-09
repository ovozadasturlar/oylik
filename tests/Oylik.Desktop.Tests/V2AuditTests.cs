using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.Tests;

/// <summary>B2.7 Audit ekrani (TZ 5.9): kim/qayerdan/nima/eski→yangi, xodim va sana filtri, kursor sahifalash, turtki, rollar.</summary>
public sealed class V2AuditTests : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("uz-test", Uz, "uz", "uz");
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private string _apiKey = "";
    private HttpClient _desktop = null!;
    private Guid _installation;
    private string _password = "";
    private OylikApi _admin = null!;
    private OylikApi _bux = null!;
    private Guid _october;
    private Guid _olim;
    private Guid _sanjar;

    public async Task InitializeAsync()
    {
        (_desktop, _installation, _apiKey, _password) = await _server.RegisterV2Async();
        _admin = await ApiAsync("admin", _password, "admin-pc");
        await _admin.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("buxgalter", "Санжар", UserRole.Buxgalter, "5555-5555"));
        _bux = await ApiAsync("buxgalter", "5555-5555", "kassa-pc");
        await _bux.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(2026, 10,
        [
            new ImportRowDto("Олим ака", 6_000_000, 200_000, 10),
            new ImportRowDto("Санжар", 5_200_000, 173_333, 8),
        ]));
        _october = (await _bux.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Single().Id;
        var employees = await _bux.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees);
        _olim = employees.Single(e => e.FullName == "Олим ака").Id;
        _sanjar = employees.Single(e => e.FullName == "Санжар").Id;

        // 14-oktabr: avans (keyingi kun — sana filtri uchun)
        _server.Clock.Now = new DateTimeOffset(2026, 10, 14, 10, 0, 0, Uz);
        await _admin.LoginAsync("admin", _password); // sessiya 12 soat
        await _bux.LoginAsync("buxgalter", "5555-5555");
        await _bux.PostAsync<AdvanceDto>(ApiV2.Routes.PeriodAdvances(_october), new CreateAdvanceRequest(_sanjar, new DateOnly(2026, 10, 14), 300_000, "kassa"));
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

    private async Task<AuditPageViewModel> PageAsync(int pageSize = 100)
    {
        var page = new AuditPageViewModel(_bux, Zone, pageSize);
        await page.LoadAsync();
        page.Error.Should().BeNull();
        return page;
    }

    /// <summary>0.3.5: telefonni uzish Audit'da — «Telefon uzildi», kim va qaysi kompyuterdan, uzilgan telefon nomi; takror uzish — bitta yozuv.</summary>
    [AvaloniaFact]
    public async Task Phone_deactivation_is_shown_once_in_audit()
    {
        var (_, deviceId) = await _server.PairAsync(_desktop, _installation, "Sinov telefon");
        (await _admin.DeactivateDeviceAsync(deviceId)).IsActive.Should().BeFalse();
        (await _admin.DeactivateDeviceAsync(deviceId)).IsActive.Should().BeFalse("takror bosish — o'sha javob");

        var page = await PageAsync();
        var row = page.Items.Should().ContainSingle(r => r.Dto.Action == "Device.Deactivated").Subject;
        (row.What, row.Who, row.Where, row.Change).Should().Be(("Telefon uzildi", "admin", "Korxona", "— → Sinov telefon"));
    }

    /// <summary>
    /// 0.3.5: telefon va kompyuter kaliti voqealari 3 tilda bitta tushunarli ibora — xom «Device · Deactivated» yoki kalit uchun noto'g'ri
    /// «Seans yopildi» emas.
    /// </summary>
    [Theory]
    [InlineData("uz-Latn", "Telefon uzildi", "Telefon qayta bog'landi (eskisi uzildi)", "Telefon qayta bog'landi")]
    [InlineData("uz-Cyrl", "Telefon uzildi", "Telefon qayta bog'landi (eskisi uzildi)", "Telefon qayta bog'landi")] // kirill — lotindan o'giriladi
    [InlineData("ru", "Телефон отвязан", "Телефон привязан заново (старый отвязан)", "Телефон привязан заново")]
    public void Phone_and_computer_key_events_have_readable_labels(string lang, string deactivated, string replaced, string rebound)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        try
        {
            if (lang == "uz-Cyrl")
                (deactivated, replaced, rebound) = (UzCyrillic.FromLatin(deactivated), UzCyrillic.FromLatin(replaced), UzCyrillic.FromLatin(rebound));
            var labels = new[] { "Device.Deactivated", "Device.Replaced", "ApiKey.Revoked", "ApiKey.Replaced", "Device.Rebound" }.Select(Strings.AuditActionV2).ToList();
            labels.Take(2).Should().Equal(deactivated, replaced);
            labels[4].Should().Be(rebound, "0.3.5: bitta telefon — bitta qator, qayta bog'landi");
            labels.Should().OnlyHaveUniqueItems()
                .And.NotContain(l => l.Contains("Device") || l.Contains("ApiKey") || l.Contains("Deactivated") || l.Contains("Replaced") || l.Contains("Revoked")
                    || l.Contains("Rebound"), "xom nom chiqmaydi");
            labels[2].Should().NotContain(Strings.AuditField("Revoked"), "kalit bekor qilish — seans emas");
            if (lang != "uz-Latn")
                labels.Should().OnlyContain(l => !l.Any(c => char.IsAsciiLetter(c)), $"{lang}: tarjima qilingan");
        }
        finally
        {
            Strings.SetLanguage(UiLanguage.UzLatn);
        }
    }

    [AvaloniaFact]
    public async Task Newest_first_with_who_where_employee_and_localized_action()
    {
        var page = await PageAsync();
        page.Items.Should().NotBeEmpty();
        page.Items.Select(i => i.Dto.Id).Should().BeInDescendingOrder();
        page.HasMore.Should().BeFalse();
        page.EmployeeOptions.Select(o => o.Name).Should().Equal(Strings.AllEmployees, "Олим ака", "Санжар");

        var advance = page.Items.First();
        advance.Should().Match<AuditRowV2>(r => r.Who == "buxgalter" && r.Where == "Korxona" /* kalit nomi — JOIN bilan har PC o'z kaliti */ && r.Employee == "Санжар"
                                                && r.At == "14.10.2026 10:00" && r.What == Strings.AuditActionV2(r.Dto.Action));
        advance.Dto.Action.Should().StartWith("Advance.");
        advance.What.Should().Be($"{Strings.AuditEntityV2("Advance")} · {Strings.AuditField("Amount")}");
        advance.Change.Should().Contain("→").And.Contain("300");
        advance.Details.Split(Environment.NewLine).Should().Equal(advance.What, advance.Change, advance.Comment); // kesilgan ustunlar — ToolTip'da to'liq
        page.Items.Should().Contain(r => r.Employee == "Олим ака");

        Strings.SetLanguage(UiLanguage.Ru);
        try
        {
            page.RefreshTexts();
            page.EmployeeOptions[0].Name.Should().Be(Strings.AllEmployees);
            page.Items.First().What.Should().Be("Аванс · Аванс");
        }
        finally
        {
            Strings.SetLanguage(UiLanguage.UzLatn);
        }
    }

    [AvaloniaFact]
    public async Task Employee_and_date_filters_narrow_the_list()
    {
        var page = await PageAsync();
        var all = page.Items.Count;

        page.Employee = page.EmployeeOptions.Single(o => o.Name == "Олим ака");
        await page.ReloadAsync(); // so'rov setter'da boshlangan — natijasini kutamiz
        page.Items.Should().NotBeEmpty().And.OnlyContain(r => r.Dto.EmployeeId == _olim && r.Employee == "Олим ака");
        page.Query(null).Should().Contain($"employeeId={_olim}");

        page.Employee = page.EmployeeOptions[0];
        page.From = new DateTime(2026, 10, 14);
        page.To = new DateTime(2026, 10, 14);
        await page.ReloadAsync();
        page.Items.Should().ContainSingle().Which.Dto.Action.Should().StartWith("Advance.");
        page.Query(null).Should().Contain("from=2026-10-14T00%3A00%3A00.0000000%2B05%3A00").And.Contain("to=2026-10-15T00%3A00%3A00.0000000%2B05%3A00");

        page.From = null;
        page.To = new DateTime(2026, 10, 13);
        await page.ReloadAsync();
        page.Items.Should().HaveCount(all - 1).And.NotContain(r => r.Dto.Action.StartsWith("Advance."));

        page.From = new DateTime(2026, 11, 1);
        page.To = null;
        await page.ReloadAsync();
        page.IsEmpty.Should().BeTrue();

        page.ClearFiltersCommand.Execute(null);
        await page.ReloadAsync();
        (page.From, page.To, page.Employee!.Id).Should().Be((null, null, null));
        page.Items.Should().HaveCount(all);
    }

    [AvaloniaFact]
    public async Task Load_more_follows_the_cursor_to_the_end()
    {
        var full = (await PageAsync()).Items.Select(i => i.Dto.Id).ToList();
        full.Count.Should().BeGreaterThan(4);

        var page = await PageAsync(pageSize: 2);
        page.Items.Should().HaveCount(2);
        page.HasMore.Should().BeTrue();
        page.LoadMoreCommand.CanExecute(null).Should().BeTrue();
        for (var i = 0; page.HasMore && i < full.Count; i++) // chegarali: kursor buzilsa ham cheksiz aylanmaydi
            await page.LoadMoreCommand.ExecuteAsync(null);
        page.Items.Select(i => i.Dto.Id).Should().Equal(full, "takrorsiz va bo'shliqsiz");
        page.LoadMoreCommand.CanExecute(null).Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task Nudge_refreshes_first_page_but_not_after_load_more()
    {
        var page = await PageAsync(pageSize: 3);
        var top = page.Items[0].Dto.Id;
        await _admin.PostAsync<AdvanceDto>(ApiV2.Routes.PeriodAdvances(_october), new CreateAdvanceRequest(_olim, new DateOnly(2026, 10, 14), 100_000));
        await page.OnNudge(new SyncNudge(SyncTopic.Payroll));
        page.Items[0].Should().Match<AuditRowV2>(r => r.Dto.Id > top && r.Who == "admin" && r.Employee == "Олим ака");

        await page.LoadMoreCommand.ExecuteAsync(null);
        var count = page.Items.Count;
        await _admin.PostAsync<AdvanceDto>(ApiV2.Routes.PeriodAdvances(_october), new CreateAdvanceRequest(_olim, new DateOnly(2026, 10, 14), 50_000));
        await page.OnNudge(new SyncNudge(SyncTopic.Payroll));
        page.Items.Should().HaveCount(count, "o'qilayotgan ro'yxat sakramaydi");
    }

    [AvaloniaTheory]
    [InlineData("uz-Latn")]
    [InlineData("uz-Cyrl")]
    [InlineData("ru")]
    public async Task Toolbar_headers_and_short_columns_fit_at_1366(string lang)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        Window? window = null;
        try
        {
            var vm = await PageAsync(pageSize: 2); // «Yana yuklash» ko'rinadi
            vm.From = new DateTime(2026, 10, 1);
            vm.To = new DateTime(2026, 10, 31);
            await vm.ReloadAsync();
            vm.HasMore.Should().BeTrue();
            var page = new AuditPage { DataContext = vm };
            window = new Window { Content = new Border { Margin = new Thickness(232, 0, 0, 0), Child = page }, Width = 1366, Height = 768 };
            window.Show();
            for (var i = 0; i < 3; i++)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            var checkedTexts = new List<string>();
            foreach (var tb in page.GetVisualDescendants().OfType<TextBlock>()
                         .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
            {
                if (tb.FindAncestorOfType<TextBox>() is not null || tb.Classes.Contains("h1"))
                    continue; // sarlavha WrapPanel'da cheklovsiz — kesilmaydi (22 px qalin shrift o'lchovi headless'da farq qiladi)
                // Qatorlarda faqat qisqa ustunlar (sana, kim) to'liq sig'ishi shart; qolganlari «…» bilan, to'liq matn — ToolTip'da
                if (tb.FindAncestorOfType<DataGridCell>() is { } cell && cell.FindAncestorOfType<DataGridRow>() is { } row && cell.TranslatePoint(default, row)!.Value.X >= 260)
                    continue;
                Measure.TextWidth(tb.Text!, tb.FontSize, tb.FontWeight)
                    .Should().BeLessThanOrEqualTo(tb.Bounds.Width - tb.Padding.Left - tb.Padding.Right + 0.5, $"{lang}: «{tb.Text}»");
                if (tb.FindAncestorOfType<Button>() is { } button)
                    tb.TranslatePoint(new Point(tb.Bounds.Width, 0), button)!.Value.X.Should().BeLessThanOrEqualTo(button.Bounds.Width + 0.5, $"{lang}: «{tb.Text}» tugmada");
                checkedTexts.Add(tb.Text!);
            }
            checkedTexts.Should().Contain([Strings.AuditAt, Strings.AuditWho, Strings.AuditWhere, Strings.AuditEmployee, Strings.AuditWhat, Strings.AuditChange,
                Strings.AuditComment, Strings.AuditLoadMore, Strings.AuditClearFilters, Strings.AllEmployees, "buxgalter"]);
            checkedTexts.Should().Contain(t => t.StartsWith("14.10.2026"), "sana ustuni o'lchandi");
        }
        finally
        {
            window?.Close();
            Strings.SetLanguage(UiLanguage.UzLatn);
        }
    }

    [Fact]
    public void Audit_is_for_admin_and_buxgalter_only()
    {
        V2Permissions.CanOpen(UserRole.Admin, V2Page.Audit).Should().BeTrue();
        V2Permissions.CanOpen(UserRole.Buxgalter, V2Page.Audit).Should().BeTrue();
        V2Permissions.CanOpen(UserRole.Rahbar, V2Page.Audit).Should().BeFalse("server: audit — Writers");
        V2Permissions.CanOpen(UserRole.Qorovul, V2Page.Audit).Should().BeFalse();
        V2Permissions.PagesFor(UserRole.Rahbar).Should().Equal(V2Page.Payroll, V2Page.Employees, V2Page.Attendance, V2Page.Periods);
    }
}
