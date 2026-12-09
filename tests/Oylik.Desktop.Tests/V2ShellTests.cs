using System.Net;
using System.Net.Http.Json;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Contracts.V2;
using Oylik.Data;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.Tests;

/// <summary>
/// B2.0: v2 qobiq haqiqiy server bilan (in-process): kirish (login + parol/PIN), rol bo'yicha menyu (Qorovul — faqat Bugun),
/// «Server yo'q» (ish maydoni xotirada, qaytganda davom), sessiya tugashi (shu bo'lim saqlanadi), protokol ekranlari,
/// AppData'da faqat server.json/ui.json/logs, 3 tilda matnlar kesilmaydi.
/// </summary>
public sealed class V2ShellTests : IAsyncLifetime
{
    private const string Url = "https://oylik.example";
    private readonly TestServer _server = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-v2shell-" + Guid.NewGuid().ToString("N"));
    private readonly List<OylikApi> _apis = [];
    private readonly List<ShellViewModel> _shells = [];
    private readonly List<Window> _windows = [];
    private string _apiKey = "";
    private string _password = "";
    private Guid _installation;
    private bool _online = true;

    public async Task InitializeAsync() => (_, _installation, _apiKey, _password) = await _server.RegisterV2Async();

    public async Task DisposeAsync()
    {
        foreach (var w in _windows)
            w.Close();
        foreach (var s in _shells)
            s.Dispose();
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
        Strings.SetLanguage(UiLanguage.UzLatn);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private ServerSettings Settings(string? device = null) => ServerSettings.Create(null, Url, _apiKey, Guid.NewGuid(), deviceName: device);

    private OylikApi Api(ServerSettings settings, HttpMessageHandler? fake = null)
    {
        var api = new OylikApi(settings, _server.Clock,
            _ => fake is not null ? new HttpClient(fake) : _online ? _server.CreateClient() : new HttpClient(new DeadHandler()),
            _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        return api;
    }

    private ShellViewModel Shell(OylikApi? api = null, ClientHome? home = null, string? device = null)
    {
        var settings = Settings(device);
        var shell = new ShellViewModel(api ?? Api(settings), settings, home, ui: a => a());
        _shells.Add(shell);
        return shell;
    }

    private async Task SignInAsync(ShellViewModel shell, string login, string password)
    {
        shell.Login = login;
        shell.Password = password;
        await shell.SignInAsync();
    }

    private async Task<OylikApi> AdminAsync()
    {
        var admin = Api(Settings("admin-pc"));
        await admin.LoginAsync("admin", _password);
        return admin;
    }

    /// <summary>B4 (1i): 5 ta noto'g'ri parol — hisob qulfi; kirish oynasi necha daqiqa qolganini tilda ko'rsatadi.</summary>
    [AvaloniaFact]
    public async Task Locked_account_shows_minutes_left_on_the_login_screen()
    {
        var shell = Shell();
        await shell.StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await SignInAsync(shell, "admin", "noto'g'ri-parol");
            shell.LoginError.Should().Be(Strings.V2LoginWrong);
        }
        await SignInAsync(shell, "admin", "noto'g'ri-parol");
        shell.LoginError.Should().Be(Strings.AccountLocked(1));
        shell.Password.Should().BeEmpty();

        await SignInAsync(shell, "admin", _password);
        shell.LoginError.Should().Be(Strings.AccountLocked(1), "to'g'ri parol ham — qulf tugaguncha");
        shell.Overlay.Should().Be(ShellOverlay.Login);

        _server.Clock.Advance(TimeSpan.FromMinutes(1));
        await SignInAsync(shell, "admin", _password);
        shell.Overlay.Should().NotBe(ShellOverlay.Login);
    }

    [AvaloniaFact]
    public async Task Login_shows_menu_by_role_and_guard_sees_only_today()
    {
        var shell = Shell();
        await shell.StartAsync();
        shell.Overlay.Should().Be(ShellOverlay.Login);

        await shell.SignInAsync();
        shell.LoginError.Should().Be(Strings.V2LoginEmpty);

        await SignInAsync(shell, "admin", "noto'g'ri");
        shell.LoginError.Should().Be(Strings.V2LoginWrong);
        shell.Password.Should().BeEmpty("xato paroldan keyin maydon tozalanadi");
        shell.Overlay.Should().Be(ShellOverlay.Login);

        await SignInAsync(shell, "admin", _password);
        shell.Overlay.Should().Be(ShellOverlay.None);
        shell.Nav.Select(n => n.Page).Should().Equal(V2Page.Payroll, V2Page.Employees, V2Page.Attendance, V2Page.Periods, V2Page.Audit, V2Page.Settings);
        shell.CurrentPageKind.Should().Be(V2Page.Payroll);
        shell.RoleText.Should().Be(Strings.RoleNameV2(UserRole.Admin));

        var admin = await AdminAsync();
        await admin.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("qorovul", "Нодир", UserRole.Qorovul, "4321-8765"));
        await admin.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234-5678"));

        var guard = Shell();
        await guard.StartAsync();
        await SignInAsync(guard, "qorovul", "4321-8765");
        guard.Nav.Select(n => n.Page).Should().Equal(V2Page.Today);
        guard.Navigate(V2Page.Payroll);
        guard.CurrentPageKind.Should().Be(V2Page.Today, "rol ruxsat bermagan bo'limga o'tilmaydi");

        var boss = Shell();
        await boss.StartAsync();
        await SignInAsync(boss, "rahbar", "1234-5678");
        boss.Nav.Select(n => n.Page).Should().NotContain([V2Page.Settings, V2Page.Today]);

        await boss.SignOutAsync();
        boss.Overlay.Should().Be(ShellOverlay.Login);
        boss.Nav.Should().BeEmpty();
        boss.CurrentPage.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task Server_missing_overlays_the_workspace_and_resumes_in_place()
    {
        _online = false;
        var shell = Shell();
        await shell.StartAsync();
        shell.Overlay.Should().Be(ShellOverlay.ServerMissing);
        shell.MissingReason.Should().NotBeNullOrEmpty();
        shell.AddressText.Should().Contain(Url);

        _online = true;
        await shell.RetryNowAsync();
        shell.Overlay.Should().Be(ShellOverlay.Login);

        await SignInAsync(shell, "admin", _password);
        shell.Navigate(V2Page.Employees);
        var page = shell.CurrentPage;

        _online = false;
        await FluentActions.Awaiting(() => shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<ServerUnavailableException>();
        shell.Overlay.Should().Be(ShellOverlay.ServerMissing);
        shell.CurrentPage.Should().BeSameAs(page, "ochiq bo'lim xotirada qoladi");

        await shell.RetryNowAsync();
        shell.Overlay.Should().Be(ShellOverlay.ServerMissing, "server hali yo'q");

        _online = true;
        await shell.RetryNowAsync();
        shell.Overlay.Should().Be(ShellOverlay.None, "sessiya bor — to'g'ri ish maydoniga");
        shell.CurrentPage.Should().BeSameAs(page);
        shell.CurrentPageKind.Should().Be(V2Page.Employees);
    }

    [AvaloniaFact]
    public async Task Expired_session_asks_to_sign_in_again_and_keeps_the_open_page()
    {
        var shell = Shell(device: "PC-1");
        await shell.StartAsync();
        await SignInAsync(shell, "admin", _password);
        shell.Navigate(V2Page.Periods);
        var page = shell.CurrentPage;

        var admin = await AdminAsync();
        var sessions = await admin.GetAsync<List<SessionDto>>(ApiV2.Routes.Sessions);
        await admin.DeleteAsync(ApiV2.Routes.Session(sessions.Single(s => s.DeviceName == "PC-1").Id));

        await FluentActions.Awaiting(() => shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<SessionExpiredException>();
        shell.Overlay.Should().Be(ShellOverlay.Login);
        shell.LoginError.Should().Be(Strings.V2SessionExpired);
        shell.Login.Should().Be("admin", "login eslab qolinadi — faqat parol so'raladi");

        await SignInAsync(shell, "admin", _password);
        shell.Overlay.Should().Be(ShellOverlay.None);
        shell.CurrentPage.Should().BeSameAs(page, "o'sha foydalanuvchi — ish maydoni saqlanadi");

        // boshqa foydalanuvchi kirsa — ish maydoni yangidan (oldingi kiritilganlar unga ko'rinmaydi)
        await admin.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("buxgalter", "Санжар", UserRole.Buxgalter, "5555-5555"));
        await admin.DeleteAsync(ApiV2.Routes.Session((await admin.GetAsync<List<SessionDto>>(ApiV2.Routes.Sessions)).Single(s => s.DeviceName == "PC-1").Id));
        await FluentActions.Awaiting(() => shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<SessionExpiredException>();
        await SignInAsync(shell, "buxgalter", "5555-5555");
        shell.CurrentPage.Should().NotBeSameAs(page);
        shell.CurrentPageKind.Should().Be(V2Page.Payroll);
    }

    /// <summary>
    /// 0.3.4 (E5a): Sozlamalarga qaytilganda «Kompyuterlar» qayta o'qiladi — turtki yetmagan bo'lsa ham (bu yerda hub umuman ulanmaydi)
    /// yangi ulangan agent ko'rinadi; ilgari faqat Oylik.exe qayta ochilganda ko'rinardi.
    /// </summary>
    [AvaloniaFact]
    public async Task Settings_page_reloads_computers_when_shown_again()
    {
        var settings = Settings("PC-1");
        var api = new OylikApi(settings, _server.Clock, _ => _server.CreateClient(), _ => new DeadHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        var shell = Shell(api);
        await shell.StartAsync();
        await SignInAsync(shell, "admin", _password);
        shell.Navigate(V2Page.Settings);
        var page = (SettingsPageViewModel)shell.CurrentPage!;
        await shell.FirstLoadAsync(V2Page.Settings);
        page.Computers.Should().ContainSingle();
        shell.Navigate(V2Page.Employees);

        var admin = await AdminAsync();
        var code = await admin.PostAsync<Oylik.Contracts.JoinCodeResponse>(Oylik.Contracts.Api.Routes.JoinCodes(_installation),
            new Oylik.Contracts.CreateJoinCodeRequest(Oylik.Contracts.ClientKind.Agent));
        (await _server.CreateClient().PostAsJsonAsync(Oylik.Contracts.Api.Routes.JoinInstallation,
            new Oylik.Contracts.JoinInstallationRequest(_installation, code.Code, "Ombor (agent)", Oylik.Contracts.ClientKind.Agent),
            Oylik.Contracts.Api.Json)).EnsureSuccessStatusCode();
        await Task.Delay(300);
        page.Computers.Should().ContainSingle("turtki yo'q — sahifa o'zi yangilanmaydi");

        shell.Navigate(V2Page.Settings);
        shell.CurrentPage.Should().BeSameAs(page);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (page.Computers.Count < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        page.Computers.Select(c => c.Name).Should().Contain("Ombor (agent)", "qaytilganda qayta o'qildi");
    }

    /// <summary>
    /// 3c: «Server yo'q» yopilganda ochiq bo'limlar qayta o'qiydi (server yo'q paytidagi o'zgarishlar ko'rinadi), yozilgan, saqlanmagan
    /// qiymat saqlanadi; sessiya tugab, o'sha foydalanuvchi qayta kirganda ham.
    /// </summary>
    [AvaloniaFact]
    public async Task Server_back_reloads_open_pages_and_keeps_typed_values()
    {
        var shell = Shell(device: "PC-1");
        await shell.StartAsync();
        await SignInAsync(shell, "admin", _password);
        shell.Navigate(V2Page.Employees);
        var employees = (EmployeesPageViewModel)shell.CurrentPage!;
        shell.Navigate(V2Page.Settings);
        var settings = (SettingsPageViewModel)shell.CurrentPage!;
        await shell.FirstLoadAsync(V2Page.Employees);
        await shell.FirstLoadAsync(V2Page.Settings);
        settings.CompanyName = "Yozilgan nom";

        // Boshqa kompyuter — shu shell'ning tarmog'i uzilgan paytda ham serverga yetadi.
        var admin = Api(Settings("admin-pc"), _server.Server.CreateHandler());
        await admin.LoginAsync("admin", _password);

        _online = false;
        await FluentActions.Awaiting(() => shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<ServerUnavailableException>();
        shell.Overlay.Should().Be(ShellOverlay.ServerMissing);
        await admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Uzilishda Qo'shilgan"));
        await admin.PostAsync<BranchDto>(ApiV2.Routes.Branches, new CreateBranchRequest("Sergeli"));

        _online = true;
        await shell.RetryNowAsync();
        shell.Overlay.Should().Be(ShellOverlay.None);
        await shell.Refreshing;
        employees.Rows.Should().Contain(r => r.Name == "Uzilishda Qo'shilgan", "server yo'q paytidagi o'zgarish ko'rinadi");
        settings.Branches.Should().Contain(b => b.NameText == "Sergeli");
        settings.CompanyName.Should().Be("Yozilgan nom", "saqlanmagan kiritish qayta o'qishda o'chmaydi");
        settings.IsDirty.Should().BeTrue();
        shell.CurrentPage.Should().BeSameAs(settings);

        // Sessiya tugadi, shu paytda boshqa kompyuter xodim qo'shdi — o'sha foydalanuvchi qayta kirgach ko'rinadi.
        await admin.DeleteAsync(ApiV2.Routes.Session((await admin.GetAsync<List<SessionDto>>(ApiV2.Routes.Sessions)).Single(s => s.DeviceName == "PC-1").Id));
        await FluentActions.Awaiting(() => shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<SessionExpiredException>();
        await admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sessiyasiz Qo'shilgan"));
        await SignInAsync(shell, "admin", _password);
        shell.Overlay.Should().Be(ShellOverlay.None);
        await shell.Refreshing;
        employees.Rows.Should().Contain(r => r.Name == "Sessiyasiz Qo'shilgan");
        settings.CompanyName.Should().Be("Yozilgan nom");
    }

    /// <summary>
    /// 3c: realtime uzilib qayta ulansa (Disconnected → Connecting → Connected) ochiq bo'limlar qayta o'qiydi; birinchi ulanish
    /// (Connecting → Connected) va uzilishsiz takroriy Connected — o'qimaydi.
    /// </summary>
    [AvaloniaFact]
    public async Task Realtime_reconnect_reloads_open_pages_but_first_connect_does_not()
    {
        var settings = Settings("PC-1");
        var api = new RealtimeProbeApi(Api(settings));
        var shell = new ShellViewModel(api, settings, ui: a => a());
        _shells.Add(shell);
        await shell.StartAsync();
        await SignInAsync(shell, "admin", _password);
        shell.Navigate(V2Page.Employees);
        var employees = (EmployeesPageViewModel)shell.CurrentPage!;
        await shell.FirstLoadAsync(V2Page.Employees);
        var admin = await AdminAsync();
        await admin.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Uzilishda Qo'shilgan"));

        var gets = api.Gets;
        api.Raise(Oylik.Client.Connection.RealtimeState.Connecting);
        api.Raise(Oylik.Client.Connection.RealtimeState.Connected);
        await shell.Refreshing;
        api.Gets.Should().Be(gets, "birinchi ulanish — bo'lim endigina yuklangan, qayta o'qilmaydi");
        employees.Rows.Should().NotContain(r => r.Name == "Uzilishda Qo'shilgan");

        api.Raise(Oylik.Client.Connection.RealtimeState.Disconnected);
        api.Raise(Oylik.Client.Connection.RealtimeState.Connecting);
        api.Raise(Oylik.Client.Connection.RealtimeState.Connected);
        await shell.Refreshing;
        employees.Rows.Should().Contain(r => r.Name == "Uzilishda Qo'shilgan", "uzilish paytidagi turtki yo'qolgan — qayta o'qildi");

        gets = api.Gets;
        api.Raise(Oylik.Client.Connection.RealtimeState.Connected);
        await shell.Refreshing;
        api.Gets.Should().Be(gets, "uzilishsiz Connected — qayta o'qilmaydi");
    }

    /// <summary>
    /// B4 (1i): yangilanishdan oldin ochilgan sessiya (kalitga bog'lanmagan, ApiKeyId null) yangi qoidada — 401 SESSION_EXPIRED (500 emas):
    /// desktop odatdagi «sessiya tugadi» oynasini ko'rsatadi, qayta kirish o'z kaliti bilan bog'langan sessiya ochadi.
    /// </summary>
    [AvaloniaFact]
    public async Task Session_opened_before_the_update_without_a_key_asks_to_sign_in_again()
    {
        var shell = Shell(device: "PC-1");
        await shell.StartAsync();
        await SignInAsync(shell, "admin", _password);
        shell.Navigate(V2Page.Periods);
        var page = shell.CurrentPage;

        using (var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(_server.Services))
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Server.ServerDb>(scope.ServiceProvider);
            var session = db.Sessions.Single(s => s.DeviceName == "PC-1");
            session.ApiKeyId.Should().NotBeNull();
            session.ApiKeyId = null; // eski server yozgan sessiya
            await db.SaveChangesAsync();
        }

        await FluentActions.Awaiting(() => shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<SessionExpiredException>();
        shell.Overlay.Should().Be(ShellOverlay.Login);
        shell.LoginError.Should().Be(Strings.V2SessionExpired);

        await SignInAsync(shell, "admin", _password);
        shell.Overlay.Should().Be(ShellOverlay.None);
        shell.CurrentPage.Should().BeSameAs(page);
        (await shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().NotBeNull("yangi sessiya kalitga bog'langan");
    }

    [AvaloniaTheory]
    [InlineData(null, ShellOverlay.UpdateServer)]
    [InlineData(3, ShellOverlay.UpdateApp)]
    public async Task Protocol_mismatch_shows_who_must_update(int? protocol, ShellOverlay expected)
    {
        var settings = Settings();
        var shell = Shell(Api(settings, new HealthOnly(protocol)));
        await shell.StartAsync();
        shell.Overlay.Should().Be(expected);
        shell.ProtocolText.Should().Be(Strings.ProtocolDetail(protocol ?? 1, ApiV2.Protocol));
        shell.UpdateTitle.Should().Be(expected == ShellOverlay.UpdateApp ? Strings.UpdateAppTitle : Strings.UpdateServerTitle);
    }

    [AvaloniaFact]
    public async Task V2_home_holds_only_server_json_ui_json_and_logs()
    {
        var home = new ClientHome(_root);
        var settings = Settings();
        settings.Write(home);
        DesktopHome.Prepare(home);

        var shell = new ShellViewModel(Api(settings), settings, home, ui: a => a());
        _shells.Add(shell);
        await shell.StartAsync();
        await SignInAsync(shell, "admin", _password);
        shell.LanguageIndex = (int)UiLanguage.Ru;
        foreach (var page in shell.Nav.Select(n => n.Page).ToList())
            shell.Navigate(page);

        Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(_root, p))
            .Should().BeEquivalentTo("server.json", "ui.json", "logs");
        var serverJson = File.ReadAllText(home.ServerFile);
        if (OperatingSystem.IsWindows())
            serverJson.Should().NotContain(_apiKey, "kalit DPAPI bilan");
        ServerSettings.Read(home)!.ApiKey.Should().Be(_apiKey);
        File.ReadAllText(home.UiFile).Should().NotContain(_password);
        UiSettings.Read(home).Should().Be(new UiSettings("ru", Core.Domain.UiTheme.Light, null, "admin"));

        // B2.8: server.json yo'q (yangi o'rnatish) — ham faqat logs; baza/zaxira papkasi yaratilmaydi
        var freshRoot = Path.Combine(_root, "fresh");
        DesktopHome.Prepare(new ClientHome(freshRoot));
        Directory.EnumerateFileSystemEntries(freshRoot).Select(Path.GetFileName).Should().Equal("logs");
    }

    /// <summary>B2.8d: eski qobiq kalitlari jim e'tiborsiz qolmaydi — yangi vositaga yo'naltiradi (Main: stderr + kod 2).</summary>
    [Theory]
    [InlineData("--export-legacy a.db b.json", "Oylik.LegacyExport")]
    [InlineData("--snapshot out --seed docs/sample.xlsx", "tools/Oylik.DemoServer")]
    [InlineData("--snapshot out --switch-lang ru", "tools/Oylik.DemoServer")]
    [InlineData("--snapshot out --switch-theme dark", "tools/Oylik.DemoServer")]
    public void Retired_command_line_options_point_to_the_new_tool(string args, string tool) =>
        DesktopArgs.Retired(args.Split(' ')).Should().Contain(tool);

    [Theory]
    [InlineData("")]
    [InlineData("--snapshot out --lang ru --theme dark")]
    [InlineData("--snapshot out --server http://127.0.0.1:5000 --login admin")]
    public void Current_options_are_not_retired(string args) =>
        DesktopArgs.Retired(args.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Should().BeNull();

    // ---------- Kesilmaydi: 3 tilda har qatlam va menyu (haqiqiy NotoSans o'lchovi) ----------

    [AvaloniaTheory]
    [InlineData(UiLanguage.UzLatn)]
    [InlineData(UiLanguage.UzCyrl)]
    [InlineData(UiLanguage.Ru)]
    public async Task No_text_is_cut_on_any_overlay_or_in_the_menu(UiLanguage language)
    {
        Strings.SetLanguage(language);
        var shell = Shell();
        var window = Show(shell);
        await shell.StartAsync();
        shell.LoginError = Strings.V2SessionExpired; // eng uzun xato matni
        AssertNothingCut(window, "Login");

        await SignInAsync(shell, "admin", _password);
        AssertNothingCut(window, "Workspace");
        AssertMenuIcons(window, shell.Nav.Count);

        shell.ShowMissing("Connection refused (192.0.2.10:5000)");
        shell.RetryText = Strings.ServerRetryIn(30);
        AssertNothingCut(window, "ServerMissing");
        // B4 (3d): manzil formasi ochiq, eng uzun xato bilan
        shell.AddressEditor.EditCommand.Execute(null);
        shell.AddressEditor.Message = Strings.ServerAddressOtherServer("http://192.0.2.99:5000");
        AssertNothingCut(window, "ServerMissing-address");
        window.FindControl<ServerAddressPanel>("ServerAddressPanel")!.FindControl<TextBox>("LocalUrlBox")!.IsEffectivelyVisible.Should().BeTrue();
        shell.AddressEditor.CancelCommand.Execute(null);

        foreach (var protocol in new int?[] { null, 3 })
        {
            var update = Shell(Api(Settings(), new HealthOnly(protocol)));
            var w = Show(update);
            await update.StartAsync();
            AssertNothingCut(w, $"Update-{protocol}");
        }
    }

    /// <summary>0.3.5: har sahifa (qorovulning «Bugun»i ham) menyu belgisiga ega; v1 qobig'idagi belgilar aynan o'sha.</summary>
    [AvaloniaFact]
    public void Every_page_has_its_menu_icon()
    {
        var v1 = new Dictionary<V2Page, string>
        {
            [V2Page.Payroll] = "M3,4 H21 V20 H3 Z M3,10 H21 M9,4 V20",
            [V2Page.Employees] = "M12,12 A4,4 0 1 0 12,4 A4,4 0 1 0 12,12 M4,21 C4,16 8,14 12,14 C16,14 20,16 20,21 Z",
            [V2Page.Attendance] = "M12,2 A10,10 0 1 0 12,22 A10,10 0 1 0 12,2 M11,6 H13 V12 L16,14 L15,15.5 L11,13 Z",
            [V2Page.Periods] = "M3,5 H21 V21 H3 Z M3,10 H21 M8,3 V7 M16,3 V7",
            [V2Page.Audit] = "M4,5 H20 V7 H4 Z M4,11 H15 V13 H4 Z M4,17 H11 V19 H4 Z",
            [V2Page.Settings] = "M12,8 A4,4 0 1 0 12,16 A4,4 0 1 0 12,8 M11,1 H13 V5 H11 Z M11,19 H13 V23 H11 Z M1,11 H5 V13 H1 Z M19,11 H23 V13 H19 Z",
        };
        foreach (var page in Enum.GetValues<V2Page>())
        {
            NavItem.IconData(page).Should().NotBeNullOrWhiteSpace($"{page}: belgisiz sahifa");
            var bounds = new NavItem(page).Icon!.Bounds;
            (bounds.Width > 0 && bounds.Height > 0 && bounds.Right <= 24 && bounds.Bottom <= 24).Should().BeTrue($"{page}: 24×24 belgi ({bounds})");
            if (v1.TryGetValue(page, out var data))
                NavItem.IconData(page).Should().Be(data, $"{page}: v1 belgisi aynan");
        }
        Enum.GetValues<V2Page>().Select(NavItem.IconData).Should().OnlyHaveUniqueItems();
    }

    /// <summary>
    /// 0.3.5: menyuning har bandida belgi ko'rinadi — 16×16, matndan oldin, chizig'i matn rangida (faol band o'z rangida); belgi yo'q yoki
    /// chiziqsiz (ko'rinmas) bo'lsa yiqiladi.
    /// </summary>
    private static void AssertMenuIcons(Window window, int count)
    {
        var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("nav") && b.IsEffectivelyVisible).ToList();
        buttons.Should().HaveCount(count).And.HaveCountGreaterThan(1);
        var strokes = new List<IBrush>();
        foreach (var button in buttons)
        {
            var text = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "NavText");
            var icon = button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "NavIcon");
            icon.IsEffectivelyVisible.Should().BeTrue(text.Text);
            icon.Data.Should().NotBeNull(text.Text);
            (icon.Bounds.Width, icon.Bounds.Height, icon.StrokeThickness > 0).Should().Be((16d, 16d, true), text.Text);
            icon.Stroke.Should().NotBeNull(text.Text).And.BeSameAs(text.Foreground, $"«{text.Text}»: belgi matn rangida");
            icon.TranslatePoint(default, button)!.Value.X.Should().BeLessThan(text.TranslatePoint(default, button)!.Value.X, "belgi matndan oldin");
            strokes.Add(icon.Stroke!);
        }
        strokes.Distinct().Should().HaveCountGreaterThan(1, "faol bandning belgisi faol rangda");
    }

    private ShellWindow Show(ShellViewModel shell)
    {
        var window = new ShellWindow { DataContext = shell, Width = 1280, Height = 760, WindowState = WindowState.Normal };
        _windows.Add(window);
        window.Show();
        return window;
    }

    /// <summary>
    /// Bir qatorli (o'ralmaydigan, «…»siz) har ko'rinadigan matn o'z kartasi / menyu paneli ichiga sig'adi: chap chekka + haqiqiy
    /// shrift kengligi ≤ konteyner kengligi − o'ng ichki chekka.
    /// </summary>
    private static void AssertNothingCut(Window window, string where)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var checkedCount = 0;
        foreach (var tb in window.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!tb.IsEffectivelyVisible || string.IsNullOrEmpty(tb.Text) || tb.TextWrapping != TextWrapping.NoWrap
                || tb.TextTrimming != TextTrimming.None || tb.FindAncestorOfType<ComboBox>() is not null)
                continue;
            if (tb.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("card") || b.Classes.Contains("v2sidebar")) is not { } box)
                continue;
            var left = tb.TranslatePoint(new Point(0, 0), box)!.Value.X;
            var width = TextWidth(tb.Text!, tb.FontSize, tb.FontWeight);
            (left + width).Should().BeLessThanOrEqualTo(box.Bounds.Width - box.Padding.Right - box.BorderThickness.Right + 0.5,
                $"{where}: «{tb.Text}» ({Strings.Language}) kesilmasin");
            checkedCount++;
        }
        checkedCount.Should().BePositive(where);
    }

    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static readonly Dictionary<string, SkiaSharp.SKTypeface> Faces = [];

    private static double TextWidth(string text, double size, FontWeight weight)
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

    /// <summary>
    /// 3c: realtime holatini test beradi (<see cref="Raise"/>); server turtkilari uzatilmaydi — qayta o'qish faqat holatdan bo'ladi.
    /// GET so'rovlari sanaladi; qolgani haqiqiy API'ga.
    /// </summary>
    private sealed class RealtimeProbeApi(IOylikApi inner) : IOylikApi
    {
        private int _gets;

        public int Gets => Volatile.Read(ref _gets);

        public void Raise(Oylik.Client.Connection.RealtimeState state) => RealtimeChanged?.Invoke(state);

        public UserSession? Session => inner.Session;
        public ApiState State => inner.State;

        public event Action? SessionExpired { add => inner.SessionExpired += value; remove => inner.SessionExpired -= value; }
        public event Action<ApiState>? StateChanged { add => inner.StateChanged += value; remove => inner.StateChanged -= value; }
        public event Action<Oylik.Contracts.SyncNudge>? Nudged { add { } remove { } }
        public event Action<Oylik.Client.Connection.RealtimeState>? RealtimeChanged;

        public Task<T> GetAsync<T>(string path, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _gets);
            return inner.GetAsync<T>(path, ct);
        }

        public Task<Oylik.Contracts.HealthResponse> CheckAsync(CancellationToken ct = default) => inner.CheckAsync(ct);
        public Task<UserSession> LoginAsync(string login, string password, CancellationToken ct = default) => inner.LoginAsync(login, password, ct);
        public Task LogoutAsync(CancellationToken ct = default) => inner.LogoutAsync(ct);
        public Task<T> PostAsync<T>(string path, object? body, CancellationToken ct = default) => inner.PostAsync<T>(path, body, ct);
        public Task PostAsync(string path, object? body, CancellationToken ct = default) => inner.PostAsync(path, body, ct);
        public Task<T> PutAsync<T>(string path, object? body, CancellationToken ct = default) => inner.PutAsync<T>(path, body, ct);
        public Task<T> PatchAsync<T>(string path, object? body, CancellationToken ct = default) => inner.PatchAsync<T>(path, body, ct);
        public Task DeleteAsync(string path, CancellationToken ct = default) => inner.DeleteAsync(path, ct);
        public Task<byte[]?> GetBytesAsync(string path, CancellationToken ct = default) => inner.GetBytesAsync(path, ct);
        public Task PutBytesAsync(string path, byte[] content, string contentType, CancellationToken ct = default) =>
            inner.PutBytesAsync(path, content, contentType, ct);
    }

    private sealed class DeadHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (192.0.2.10:5000)");
    }

    private sealed class HealthOnly(int? protocol) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(
                new Contracts.HealthResponse("ok", DateTimeOffset.UnixEpoch, "1.0", Guid.NewGuid(), null, protocol), Contracts.Api.Json);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
