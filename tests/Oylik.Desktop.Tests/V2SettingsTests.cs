using System.Net.Http.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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
using UserRole = Oylik.Contracts.V2.UserRole;
using RealtimeState = Oylik.Client.Connection.RealtimeState;
using ServerClient = Oylik.Data.Sync.ServerClient;
using ClientKind = Oylik.Contracts.ClientKind;
using ScheduleKind = Oylik.Contracts.V2.ScheduleKind;

namespace Oylik.Desktop.Tests;

/// <summary>B2.5: Sozlamalar serverga qarshi — korxona/siyosat (RowVersion), tarmoqlar, jadvallar, hisoblar, terminallar (ko'rish), server.</summary>
public sealed class V2SettingsTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo Uz = TimeZoneInfo.CreateCustomTimeZone("UZ+5", TimeSpan.FromHours(5), "UZ+5", "UZ+5");
    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private readonly List<SettingsPageViewModel> _pages = [];
    private readonly ScriptedDialogs _dialogs = new();
    private string _apiKey = "";
    private string _password = "";
    private Guid _installation;
    private OylikApi _other = null!;
    private UserDto _bux = null!;

    public async Task InitializeAsync()
    {
        (_, _installation, _apiKey, _password) = await _server.RegisterV2Async();
        _other = await ApiAsync("admin", _password, "other-pc");
        _bux = await _other.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("buxgalter", "Санжар", UserRole.Buxgalter, "1234-5678"));
        await ApiAsync("buxgalter", "1234-5678", "bux-pc");
    }

    public async Task DisposeAsync()
    {
        foreach (var p in _pages)
            p.Dispose();
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
    }

    private async Task<OylikApi> ApiAsync(string login, string password, string device, string? localUrl = null)
    {
        var settings = ServerSettings.Create(localUrl, "https://oylik.example", _apiKey, _installation, deviceName: device);
        var api = new OylikApi(settings, _server.Clock, _ => _server.CreateClient(), _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        await api.LoginAsync(login, password);
        return api;
    }

    private async Task<SettingsPageViewModel> PageAsync(string? localUrl = null)
    {
        var api = await ApiAsync("admin", _password, "admin-pc", localUrl);
        var vm = new SettingsPageViewModel(api, () => _dialogs, server: api.Settings, selfUserId: api.Session!.User.Id, zone: Uz, clock: _server.Clock);
        _pages.Add(vm);
        await vm.LoadAsync();
        vm.Error.Should().BeNull();
        return vm;
    }

    private async Task<SettingsDto> ServerSettingsAsync() => await _other.GetAsync<SettingsDto>(ApiV2.Routes.Settings);

    /// <summary>A1: kompyuter va agent ulanish kodi — faqat Admin; Buxgalter sessiyasida server 403 → aniq matn, kod ko'rinmaydi.</summary>
    [AvaloniaFact]
    public async Task Join_codes_are_admin_only()
    {
        V2Permissions.CanOpen(UserRole.Buxgalter, V2Page.Settings).Should().BeFalse("Sozlamalar (kod tugmalari) Buxgalterga ochilmaydi");
        var api = await ApiAsync("buxgalter", "1234-5678", "bux-pc-2");
        var vm = new SettingsPageViewModel(api, () => _dialogs, server: api.Settings, selfUserId: api.Session!.User.Id, zone: Uz, clock: _server.Clock);
        _pages.Add(vm);

        await vm.CreateAgentJoinCodeCommand.ExecuteAsync(null);
        (vm.HasJoinCode, vm.Error).Should().Be((false, Strings.JoinCodeAdminOnly));
        vm.DismissErrorCommand.Execute(null);
        await vm.CreateDesktopJoinCodeCommand.ExecuteAsync(null);
        (vm.HasJoinCode, vm.Error).Should().Be((false, Strings.JoinCodeAdminOnly));
    }

    /// <summary>B2.8: «Ulanish kodi» — agent o'z Sozlamalar modeli bilan shu kod orqali haqiqiy serverga JOIN qiladi.</summary>
    [AvaloniaFact]
    public async Task Join_code_lets_the_agent_join_this_installation()
    {
        var vm = await PageAsync();
        vm.HasKeyApi.Should().BeTrue();
        vm.HasJoinCode.Should().BeFalse();
        await vm.CreateAgentJoinCodeCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        vm.JoinCodeValue.Should().MatchRegex("^[0-9]{6}$");
        vm.JoinCodeKindText.Should().Be(Strings.JoinCodeForAgent, "B4 (1c): tur server javobidan");
        vm.JoinCodeUntil.Should().Be(Strings.JoinCodeValidUntil(TimeZoneInfo.ConvertTime(_server.Clock.GetUtcNow().AddMinutes(10), Uz)));
        vm.InstallationIdText.Should().Be(_installation.ToString(), "kalit va ID shu o'rnatmaniki");

        var copied = new List<string>();
        vm.CopyToClipboard = t => { copied.Add(t); return Task.CompletedTask; };
        await vm.CopyJoinCodeCommand.ExecuteAsync(null);
        copied.Should().Equal(Strings.JoinCopyText(_installation.ToString(), vm.JoinCodeValue!));

        var home = Path.Combine(Path.GetTempPath(), "oylik-v2-agent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            using var store = new Oylik.Data.Agent.AgentStore(new Oylik.Data.AppPaths(home));
            await store.OpenAsync();
            var http = _server.CreateClient();
            var model = new Oylik.Data.Agent.AgentSettingsModel(store, _server.Clock, serverHttp: _ => http);
            await model.LoadAsync();
            var url = http.BaseAddress!.ToString();
            var joined = await model.JoinAsync(null, url, _installation.ToString(), vm.JoinCodeValue!);
            joined.Ok.Should().BeTrue(joined.Error);
            (await model.JoinAsync(null, url, _installation.ToString(), vm.JoinCodeValue!)).Outcome
                .Should().Be(Oylik.Data.Agent.AgentJoinOutcome.CodeUsed, "kod bir martalik");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(home, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// B4 (1h): Sozlamalar → «Kompyuterlar» — joriy kalit (tugmasiz), JOIN qilgan kompyuter va agent; boshqasini «Bekor qilish» tasdiq bilan,
    /// bekor qilingan kalit bilan kirib bo'lmaydi.
    /// </summary>
    [AvaloniaFact]
    public async Task Computers_list_shows_machine_keys_and_revokes_another_one()
    {
        var vm = await PageAsync();
        var current = vm.Computers.Should().ContainSingle().Subject;
        (current.IsCurrent, current.CanRevoke, current.KindText, current.StateText)
            .Should().Be((true, false, Strings.ComputerKindDesktop, Strings.ComputerCurrent));
        current.LastSeenText.Should().NotBe(Strings.ComputerNeverSeen, "shu kalit bilan so'rov keldi");
        (vm.HasRevokedComputers, vm.RevokedComputers.Count).Should().Be((false, 0), "0.3.5: bekor qilingan yo'q — guruh ko'rinmaydi");

        async Task<string> JoinAsync(ClientKind kind, string name)
        {
            _server.Clock.Advance(TimeSpan.FromMinutes(1)); // qo'shilgan vaqti farqli — server tartibi aniq
            await (kind == ClientKind.Agent ? vm.CreateAgentJoinCodeCommand : vm.CreateDesktopJoinCodeCommand).ExecuteAsync(null);
            var res = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
                new JoinInstallationRequest(_installation, vm.JoinCodeValue!, name, kind), Api.Json);
            res.EnsureSuccessStatusCode();
            return (await res.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
        }
        var kassaKey = await JoinAsync(ClientKind.Desktop, "Kassa-PC");
        await vm.OnNudge(new SyncNudge(SyncTopic.All)); // 3c: qayta ulanishdagi to'liq qayta o'qish
        vm.Computers.Select(c => c.Name).Should().Equal(current.Name, "Kassa-PC");
        await JoinAsync(ClientKind.Agent, "Ombor-agent");
        await vm.OnNudge(new SyncNudge(SyncTopic.Devices));
        vm.Computers.Select(c => c.Name).Should().Equal(current.Name, "Kassa-PC", "Ombor-agent");
        var kassa = vm.Computers[1];
        (kassa.CanRevoke, kassa.KindText, kassa.StateText, kassa.ShowLastSeen)
            .Should().Be((true, Strings.ComputerKindDesktop, Strings.ComputerOfflineNeverSeen, false), "0.3.4: holat — hali ulanmagan");
        current.ShowLastSeen.Should().BeTrue();
        vm.Computers[2].KindText.Should().Be(Strings.ComputerKindAgent);

        // 0.3.4 (E5): so'rov kelgan kalit — «onlayn»; OnlineWithin'dan ortiq jim — «oflayn · oxirgi aloqa …» (sahifaga qaytilganda yangilanadi)
        var kassaHttp0 = _server.CreateClient();
        kassaHttp0.DefaultRequestHeaders.Add(Api.ApiKeyHeader, kassaKey);
        (await kassaHttp0.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode();
        var seenAt = _server.Clock.GetUtcNow();
        await vm.OnNudge(new SyncNudge(SyncTopic.Devices)); // server: kassaning birinchi aloqasi → Devices turtkisi (sahifaga qaytilmaydi)
        ComputerRowV2.OnlineWithin.Should().Be(Oylik.Server.ApiKeyAuth.OnlineWithin, "server «qaytish» turtkisi bilan bir xil chegara");
        (vm.Computers[1].Name, vm.Computers[1].IsOnline, vm.Computers[1].StateText).Should().Be(("Kassa-PC", true, Strings.ComputerOnline));
        _server.Clock.Advance(ComputerRowV2.OnlineWithin);
        await vm.OnShownAgainAsync();
        vm.Computers[1].StateText.Should().Be(Strings.ComputerOnline, "chegarada hali onlayn");
        _server.Clock.Advance(TimeSpan.FromSeconds(1));
        await vm.OnShownAgainAsync();
        vm.Computers[1].StateText.Should().Be(Strings.ComputerOffline(TimeZoneInfo.ConvertTime(seenAt, Uz)));
        vm.Computers[1].StateText.Should().Contain(TimeZoneInfo.ConvertTime(seenAt, Uz).ToString("dd.MM HH:mm"));
        kassa = vm.Computers[1];

        // Joriy kalit — tugma yo'q, buyruq ham hech narsa so'ramaydi
        await vm.Computers[0].RevokeCommand.ExecuteAsync(null);
        _dialogs.Messages.Should().BeEmpty();

        _dialogs.Confirm = false;
        await kassa.RevokeCommand.ExecuteAsync(null);
        _dialogs.Messages.Should().Equal(Strings.ConfirmRevokeComputer("Kassa-PC"));
        vm.Computers[1].IsRevoked.Should().BeFalse("«Yo'q» — o'zgarmaydi");

        var otherAdmin = await PageAsync(); // boshqa Admin oynasi — Users turtkisi bilan yangilanadi
        _dialogs.Confirm = true;
        await vm.Computers[1].RevokeCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        vm.Info.Should().Be(Strings.ComputerRevokedInfo("Kassa-PC"));
        // 0.3.5: bekor qilingan — faol ro'yxatdan chiqadi, ostidagi yig'ilgan «Bekor qilinganlar · N» guruhida (bosilsa ochiladi)
        vm.Computers.Select(c => c.Name).Should().Equal(current.Name, "Ombor-agent");
        var revoked = vm.RevokedComputers.Should().ContainSingle().Subject;
        (revoked.Name, revoked.IsRevoked, revoked.CanRevoke, revoked.StateText).Should().Be(("Kassa-PC", true, false, Strings.ComputerRevoked));
        (vm.HasRevokedComputers, vm.ShowRevokedComputers, vm.RevokedComputersHeader)
            .Should().Be((true, false, "▸ " + Strings.RevokedComputersGroup(1)), "sukut bo'yicha yig'ilgan");
        Strings.RevokedComputersGroup(1).Should().Be("Bekor qilinganlar · 1");
        vm.ToggleRevokedComputersCommand.Execute(null);
        (vm.ShowRevokedComputers, vm.RevokedComputersHeader).Should().Be((true, "▾ " + Strings.RevokedComputersGroup(1)));
        await vm.OnShownAgainAsync();
        (vm.ShowRevokedComputers, vm.RevokedComputers.Single().Name).Should().Be((true, "Kassa-PC"), "qayta o'qishda ochiqligi saqlanadi");
        vm.ToggleRevokedComputersCommand.Execute(null);
        vm.ShowRevokedComputers.Should().BeFalse();
        otherAdmin.Computers.Should().ContainSingle(c => c.Name == "Kassa-PC").Which.IsRevoked.Should().BeFalse();
        await otherAdmin.OnNudge(new SyncNudge(SyncTopic.Users));
        otherAdmin.Computers.Should().NotContain(c => c.Name == "Kassa-PC");
        otherAdmin.RevokedComputers.Should().ContainSingle().Which.Name.Should().Be("Kassa-PC");

        var kassaHttp = _server.CreateClient();
        kassaHttp.DefaultRequestHeaders.Add(Api.ApiKeyHeader, kassaKey);
        (await kassaHttp.PostAsJsonAsync(ApiV2.Routes.Login, new LoginRequest("admin", _password, "Kassa-PC"), Api.Json))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized, "bekor qilingan kalit");
    }

    /// <summary>B2.8: telefon QR'i eski formatda (telefon ilovasi o'qiydi), bog'langan telefon ro'yxatda, «Uzish» tasdiq bilan.</summary>
    [AvaloniaFact]
    public async Task Phone_qr_pairs_a_phone_and_it_can_be_deactivated()
    {
        var vm = await PageAsync(localUrl: "http://192.0.2.10:5000");
        vm.HasNoDevices.Should().BeTrue();
        await vm.ShowPhoneQrCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        var qr = vm.LastPhoneQr!;
        // Ikkala manzil: Server — global (eski telefon faqat shuni o'qiydi), LocalServer — LAN manzil
        qr.Should().Match<PairingQrPayload>(p => p.Server == "https://oylik.example" && p.InstallationId == _installation
                                                 && p.LocalServer == "http://192.0.2.10:5000");
        System.Text.Json.JsonSerializer.Serialize(qr, Api.Json).Should().StartWith("{\"server\":\"https://oylik.example\",\"installationId\":", "telefon o'qiydigan format");

        var pair = await _server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(qr.InstallationId, qr.Code, "Qorovul-1"), Api.Json);
        pair.EnsureSuccessStatusCode();
        await vm.OnNudge(new SyncNudge(SyncTopic.Devices));
        var row = vm.Devices.Should().ContainSingle().Subject;
        (row.Name, row.IsActive, vm.HasNoDevices).Should().Be(("Qorovul-1", true, false));

        _dialogs.Confirm = false;
        await row.DeactivateCommand.ExecuteAsync(null);
        _dialogs.Messages.Should().Contain(Strings.ConfirmDeactivateDevice("Qorovul-1"));
        vm.Devices.Single().IsActive.Should().BeTrue("«Yo'q» — o'zgarmaydi");

        (vm.HasInactiveDevices, vm.InactiveDevices.Count).Should().Be((false, 0), "0.3.5: uzilgan yo'q — guruh ko'rinmaydi");

        _dialogs.Confirm = true;
        await vm.Devices.Single().DeactivateCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        // 0.3.5: uzilgan telefon — faol ro'yxatdan chiqadi, ostidagi yig'ilgan «Uzilganlar · N» guruhida
        (vm.Devices.Count, vm.HasNoDevices).Should().Be((0, true));
        var gone = vm.InactiveDevices.Should().ContainSingle().Subject;
        (gone.Name, gone.IsActive, gone.StateText).Should().Be(("Qorovul-1", false, Strings.DeviceInactive));
        (vm.HasInactiveDevices, vm.ShowInactiveDevices, vm.InactiveDevicesHeader)
            .Should().Be((true, false, "▸ " + Strings.InactiveDevicesGroup(1)), "sukut bo'yicha yig'ilgan");
        Strings.InactiveDevicesGroup(1).Should().Be("Uzilganlar · 1");
        vm.ToggleInactiveDevicesCommand.Execute(null);
        (vm.ShowInactiveDevices, vm.InactiveDevicesHeader).Should().Be((true, "▾ " + Strings.InactiveDevicesGroup(1)));
    }

    /// <summary>
    /// 0.3.5 (X3): terminal qatorlari (agent yaratgan va eski bazadan ko'chirishdagi «Terminal (ko'chirilgan)») — server IsTerminal bilan
    /// beradi; «Telefonlar»da (faol ham, uzilgan ham) ko'rinmaydi.
    /// </summary>
    [AvaloniaFact]
    public async Task Terminal_rows_are_not_listed_as_phones()
    {
        var vm = await PageAsync();
        var at = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        vm.ShowDevices(
        [
            new(Guid.NewGuid(), "Terminal (ko'chirilgan)", at, null, true, IsTerminal: true),
            new(Guid.NewGuid(), "Kirish", at, at, true, IsTerminal: true),
            new(Guid.NewGuid(), "Eski terminal", at, at, false, IsTerminal: true),
            new(Guid.NewGuid(), "Qorovul-1", at, at, true),
            new(Guid.NewGuid(), "Qorovul-2", at.AddDays(1), at, false),
        ]);
        vm.Devices.Select(d => d.Name).Should().Equal("Qorovul-1");
        vm.InactiveDevices.Select(d => d.Name).Should().Equal("Qorovul-2");
        vm.InactiveDevicesHeader.Should().Be("▸ " + Strings.InactiveDevicesGroup(1));

        vm.ShowDevices([new(Guid.NewGuid(), "Terminal (ko'chirilgan)", at, null, true, IsTerminal: true)]);
        (vm.Devices.Count, vm.HasNoDevices, vm.HasInactiveDevices).Should().Be((0, true, false), "faqat terminal — telefon yo'q");
    }

    [AvaloniaFact]
    public async Task Company_and_policy_are_saved_with_row_version()
    {
        var vm = await PageAsync();
        vm.IsDirty.Should().BeFalse();
        vm.CompanyName = "Namuna MChJ";
        vm.GraceMinutes = 7;
        vm.OvertimeIndex = (int)OvertimeMode.Coefficient;
        vm.OvertimeValue = 1.5m;
        vm.GreenPercent = 90;
        vm.YellowPercent = 60;
        vm.AbsentAfterMinutes.Should().Be(60, "serverdan standart");
        vm.AbsentAfterMinutes = 30;
        vm.IsDirty.Should().BeTrue();
        await vm.SaveSettingsAsync();
        vm.Error.Should().BeNull();
        vm.Info.Should().Be(Strings.SettingsSaved);
        vm.IsDirty.Should().BeFalse();

        var s = await ServerSettingsAsync();
        s.CompanyName.Should().Be("Namuna MChJ");
        s.Policy.Should().Be(new SettingsPolicyDto(7, OvertimeMode.Coefficient, 1.5m, null, 90, 60, 30));
    }

    [AvaloniaFact]
    public async Task Conflict_reloads_server_values_and_dirty_fields_survive_nudges()
    {
        var vm = await PageAsync();
        var s = await ServerSettingsAsync();
        await _other.PutAsync<SettingsDto>(ApiV2.Routes.Settings, new UpdateSettingsRequest("Boshqa PC", s.DaysInMonth, s.HoursPerDay, s.QuickEntry, s.Policy, s.RowVersion));

        vm.CompanyName = "Mening nomim";
        await vm.OnNudge(new SyncNudge(SyncTopic.Settings));
        vm.CompanyName.Should().Be("Mening nomim", "saqlanmagan kiritish turtki bilan o'chmaydi");

        await vm.SaveSettingsAsync();
        vm.Error.Should().Be(Strings.SettingsConflict);
        vm.CompanyName.Should().Be("Boshqa PC");
        vm.IsDirty.Should().BeFalse();
        (await ServerSettingsAsync()).CompanyName.Should().Be("Boshqa PC");

        await _other.PutAsync<SettingsDto>(ApiV2.Routes.Settings, (await ServerSettingsAsync()) is var c
            ? new UpdateSettingsRequest("Uchinchi", c.DaysInMonth, c.HoursPerDay, c.QuickEntry, c.Policy, c.RowVersion) : null);
        await vm.OnNudge(new SyncNudge(SyncTopic.Settings));
        vm.CompanyName.Should().Be("Uchinchi", "o'zgarish yo'q bo'lsa — turtki yangilaydi");
    }

    /// <summary>
    /// 3c: to'liq qayta o'qish (SyncTopic.All — realtime qayta ulandi / «Server yo'q» yopildi) yozilgan, saqlanmagan sozlama va filial
    /// nomini o'chirmaydi; boshqa kompyuterdagi o'zgarishlar (boshqa filial nomi, yangi filial) ko'rinadi; saqlangan nom keyingi
    /// o'qishda yangilanadi.
    /// </summary>
    [AvaloniaFact]
    public async Task Full_reload_keeps_typed_settings_and_branch_names()
    {
        await _other.PostAsync<BranchDto>(ApiV2.Routes.Branches, new CreateBranchRequest("Chilonzor"));
        var vm = await PageAsync();
        var typed = vm.Branches.Single(b => b.NameText == "Chilonzor");
        var other = vm.Branches.First(b => b.Dto.Id != typed.Dto.Id);
        vm.CompanyName = "Mening nomim";
        typed.NameText = "Yozilmoqda";

        var otherDto = (await _other.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches)).Single(b => b.Id == other.Dto.Id);
        await _other.PatchAsync<BranchDto>(ApiV2.Routes.Branch(otherDto.Id), new UpdateBranchRequest(Name: "Yunusobod", RowVersion: otherDto.RowVersion));
        await _other.PostAsync<BranchDto>(ApiV2.Routes.Branches, new CreateBranchRequest("Sergeli"));

        await vm.OnNudge(new SyncNudge(SyncTopic.All));
        vm.Error.Should().BeNull();
        vm.CompanyName.Should().Be("Mening nomim", "saqlanmagan kiritish to'liq qayta o'qishda o'chmaydi");
        vm.IsDirty.Should().BeTrue();
        typed.NameText.Should().Be("Yozilmoqda", "Enter / fokus chiqishigacha — tahrirda");
        vm.Branches.Single(b => b.Dto.Id == other.Dto.Id).NameText.Should().Be("Yunusobod", "tegilmagan qator yangilanadi");
        vm.Branches.Should().Contain(b => b.NameText == "Sergeli");

        await typed.CommitAsync();
        vm.Error.Should().BeNull();
        var saved = (await _other.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches)).Single(b => b.Id == typed.Dto.Id);
        saved.Name.Should().Be("Yozilmoqda");
        await _other.PatchAsync<BranchDto>(ApiV2.Routes.Branch(saved.Id), new UpdateBranchRequest(Name: "Olmazor", RowVersion: saved.RowVersion));
        await vm.OnNudge(new SyncNudge(SyncTopic.All));
        vm.Branches.Single(b => b.Dto.Id == saved.Id).NameText.Should().Be("Olmazor", "saqlangan nom endi tahrirda emas");
        vm.CompanyName.Should().Be("Mening nomim");
    }

    [AvaloniaFact]
    public async Task Invalid_percents_show_server_error()
    {
        var vm = await PageAsync();
        vm.GreenPercent = 50;
        vm.YellowPercent = 70;
        await vm.SaveSettingsAsync();
        vm.Error.Should().NotBeNullOrEmpty();
        vm.Info.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task Branches_add_rename_and_reorder()
    {
        var vm = await PageAsync();
        var names = vm.Branches.Select(b => b.NameText).ToList();
        names.Should().NotBeEmpty();

        _dialogs.Prompts.Enqueue("  Chilonzor ");
        await vm.AddBranchAsync();
        vm.Branches.Select(b => b.NameText).Should().Equal([.. names, "Chilonzor"]);
        vm.Branches[0].CanMoveUp.Should().BeFalse();
        vm.Branches[^1].CanMoveDown.Should().BeFalse();
        vm.Branches[^2].CanMoveDown.Should().BeTrue();

        var chilonzor = vm.Branches[^1];
        chilonzor.NameText = "Yunusobod";
        await chilonzor.CommitAsync();
        vm.Error.Should().BeNull();
        await chilonzor.MoveUpCommand.ExecuteAsync(null);
        var expected = names.ToList();
        expected.Insert(names.Count - 1, "Yunusobod");
        vm.Branches.Select(b => b.NameText).Should().Equal(expected);

        var server = await _other.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches);
        server.OrderBy(b => b.SortOrder).Select(b => b.Name).Should().Equal(expected);

        var moved = vm.Branches.Single(b => b.NameText == "Yunusobod");
        moved.NameText = "  ";
        await moved.CommitAsync();
        moved.NameText.Should().Be("Yunusobod", "bo'sh nom — eski nomga qaytadi");

        // Band nom — server xatosi ko'rinadi, nom qaytadi
        moved.NameText = names[0];
        await moved.CommitAsync();
        vm.Error.Should().NotBeNull();
        vm.Branches.Single(b => b.Dto.Id == moved.Dto.Id).NameText.Should().Be("Yunusobod");
    }

    [AvaloniaFact]
    public async Task Branch_delete_asks_and_refuses_branch_with_employees()
    {
        var vm = await PageAsync();
        _dialogs.Prompts.Enqueue("Bo'sh");
        await vm.AddBranchAsync();
        _dialogs.Prompts.Enqueue("Band");
        await vm.AddBranchAsync();
        var used = vm.Branches.Single(b => b.NameText == "Band");
        var nodir = await _other.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Нодир"));
        await _other.PatchAsync<EmployeeV2Dto>(ApiV2.Routes.Employee(nodir.Id), new UpdateEmployeeRequest(BranchId: used.Dto.Id, RowVersion: nodir.RowVersion));
        var count = vm.Branches.Count;

        _dialogs.Confirm = false;
        await vm.Branches.Single(b => b.NameText == "Bo'sh").DeleteCommand.ExecuteAsync(null);
        vm.Branches.Should().HaveCount(count, "tasdiqlanmadi");

        _dialogs.Confirm = true;
        await used.DeleteCommand.ExecuteAsync(null);
        vm.Error.Should().Be(Strings.BranchInUseV2("Band"));
        vm.Branches.Should().HaveCount(count);

        await vm.Branches.Single(b => b.NameText == "Bo'sh").DeleteCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        vm.Branches.Select(b => b.NameText).Should().NotContain("Bo'sh").And.HaveCount(count - 1);
        (await _other.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches)).Should().NotContain(b => b.Name == "Bo'sh");
    }

    [AvaloniaFact]
    public async Task Schedules_add_edit_copy_and_delete_only_unused()
    {
        var vm = await PageAsync();
        var before = vm.Schedules.Count;
        vm.ScheduleEditor = async e =>
        {
            e.Name = "Kechki smena";
            e.StartText = "14:00";
            e.DurationText = "8:00";
            e.BreakMinutes = 30;
            foreach (var d in e.Days)
                d.IsChecked = d.Day is not DayOfWeek.Saturday;
            await e.SaveAsync();
            e.Error.Should().BeNull();
        };
        await vm.AddScheduleCommand.ExecuteAsync(null);
        var added = vm.Schedules.Should().ContainSingle(s => s.Dto.Name == "Kechki smena").Subject;
        (added.Dto.Kind, added.Dto.Start, added.Dto.DurationMinutes, added.Dto.BreakMinutes).Should().Be((ScheduleKind.Weekly, "14:00", 480, 30));
        added.Dto.WeekDays.Should().Equal(1, 2, 3, 4, 5, 7);
        vm.Schedules.Should().HaveCount(before + 1);

        vm.ScheduleEditor = async e =>
        {
            e.IsCycle = true;
            e.WorkDays = 2;
            e.OffDays = 2;
            await e.SaveAsync();
        };
        await added.EditCommand.ExecuteAsync(null);
        var edited = vm.Schedules.Single(s => s.Dto.Id == added.Dto.Id);
        (edited.Dto.Name, edited.Dto.Kind, edited.Dto.WorkDays, edited.Dto.OffDays).Should().Be(("Kechki smena", ScheduleKind.Cycle, 2, 2));

        vm.ScheduleEditor = e => e.SaveAsync();
        await edited.CopyCommand.ExecuteAsync(null);
        vm.Schedules.Should().HaveCount(before + 2);
        var copy = vm.Schedules.Single(s => s.Dto.Name == Strings.ScheduleCopyName("Kechki smena"));
        copy.Dto.Id.Should().NotBe(edited.Dto.Id);

        _dialogs.Confirm = true;
        await copy.DeleteCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        vm.Schedules.Should().HaveCount(before + 1);

        // Biriktirilgan jadval — ✕ yo'q
        var employee = await _other.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees, new CreateEmployeeRequest("Сардор"));
        await _other.PutAsync<EmployeeV2Dto>(ApiV2.Routes.EmployeeSchedule(employee.Id),
            new AssignScheduleRequest(edited.Dto.Id, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 1)));
        await vm.OnNudge(new SyncNudge(SyncTopic.Schedules));
        vm.Schedules.Single(s => s.Dto.Id == edited.Dto.Id).CanDelete.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task Sample_schedule_name_is_kept_when_not_changed()
    {
        Strings.SetLanguage(UiLanguage.Ru);
        try
        {
            var vm = await PageAsync();
            var row = vm.Schedules.Single(s => s.Dto.Id == Core.Domain.WorkSchedule.SampleDaytimeId);
            row.Name.Should().NotBe(row.Dto.Name, "namuna nomi tarjimada");
            vm.ScheduleEditor = async e =>
            {
                e.Name.Should().Be(row.Name);
                e.StartText = "09:00";
                await e.SaveAsync();
                e.Error.Should().BeNull();
            };
            await row.EditCommand.ExecuteAsync(null);
            var saved = vm.Schedules.Single(s => s.Dto.Id == row.Dto.Id).Dto;
            (saved.Name, saved.Start).Should().Be((row.Dto.Name, "09:00"), "tarjima emas, asl nomi saqlanadi");
        }
        finally
        {
            Strings.SetLanguage(UiLanguage.UzLatn);
        }
    }

    [AvaloniaFact]
    public async Task Accounts_create_role_active_password_and_sessions()
    {
        var vm = await PageAsync();
        vm.Users.Select(u => u.Dto.Login).Should().Contain(["admin", "buxgalter"]);
        var self = vm.Users.Single(u => u.Dto.Login == "admin");
        self.IsSelf.Should().BeTrue();
        self.Login.Should().Contain(Strings.YouMark);
        var bux = vm.Users.Single(u => u.Dto.Id == _bux.Id);
        bux.Sessions.Should().Be(1);
        bux.CanCloseSessions.Should().BeTrue();

        // Yangi hisob
        vm.NewUserEditor = async e =>
        {
            e.Login = "qorovul";
            e.Name = "Нодир";
            e.Role = e.Roles.Single(r => r.Role == UserRole.Qorovul);
            e.Password = "1234567";
            await e.SaveAsync();
            e.Error.Should().Be(Strings.PasswordTooShort, "B4 (1i): kamida 8 belgi — serverga bormasdan");
            e.Password = "5678-1234";
            await e.SaveAsync();
            e.Error.Should().BeNull();
        };
        await vm.AddUserCommand.ExecuteAsync(null);
        var guard = vm.Users.Single(u => u.Dto.Login == "qorovul");
        guard.Role!.Role.Should().Be(UserRole.Qorovul);

        // Rol
        bux.Role = bux.Roles.Single(r => r.Role == UserRole.Rahbar);
        await WaitAsync(() => vm.Users.Single(u => u.Dto.Id == _bux.Id).Dto.Role == UserRole.Rahbar);
        (await _other.GetAsync<List<UserDto>>(ApiV2.Routes.Users)).Single(u => u.Id == _bux.Id).Role.Should().Be(UserRole.Rahbar);

        // Oxirgi faol Admin — server rad etadi, qator qaytadi
        self.Role = self.Roles.Single(r => r.Role == UserRole.Buxgalter);
        await WaitAsync(() => vm.Error is not null);
        await WaitAsync(() => vm.Users.Single(u => u.Dto.Login == "admin").Role!.Role == UserRole.Admin);
        self.Role!.Role.Should().Be(UserRole.Admin);

        // Sessiyalarni yopish
        bux = vm.Users.Single(u => u.Dto.Id == _bux.Id);
        _dialogs.Confirm = true;
        await bux.CloseSessionsCommand.ExecuteAsync(null);
        vm.Users.Single(u => u.Dto.Id == _bux.Id).Sessions.Should().Be(0);

        // Parol (boshqa hisob — joriy parolsiz)
        vm.PasswordEditor = async p =>
        {
            p.IsSelf.Should().BeFalse();
            p.Hint.Should().Be(Strings.PasswordPrompt("buxgalter"));
            p.NewPassword = p.RepeatPassword = "9999-9999";
            await p.SaveAsync();
            p.Error.Should().BeNull();
        };
        await vm.Users.Single(u => u.Dto.Id == _bux.Id).SetPasswordCommand.ExecuteAsync(null);
        vm.Info.Should().Be(Strings.PasswordChanged("buxgalter"));
        await FluentActions.Awaiting(() => ApiAsync("buxgalter", "9999-9999", "bux2")).Should().NotThrowAsync();

        // Faollik: nofaol — sessiyalar yopiladi
        vm.Users.Single(u => u.Dto.Id == _bux.Id).IsActive = false;
        await WaitAsync(() => vm.Users.Single(u => u.Dto.Id == _bux.Id).Dto.IsActive == false);
        vm.Users.Single(u => u.Dto.Id == _bux.Id).Sessions.Should().Be(0);
    }

    /// <summary>B4 (1i): o'z paroli — joriy parol majburiy (Admin ham), kamida 8 belgi, takrori mos; bekor qilinsa hech narsa o'zgarmaydi.</summary>
    [AvaloniaFact]
    public async Task Own_password_change_asks_for_the_current_password_length_and_repeat()
    {
        var vm = await PageAsync();
        var self = vm.Users.Single(u => u.IsSelf);

        var info = vm.Info;
        vm.PasswordEditor = _ => Task.CompletedTask; // oyna yopildi
        await self.SetPasswordCommand.ExecuteAsync(null);
        vm.Info.Should().Be(info, "bekor qilindi — xabar yo'q");

        vm.PasswordEditor = async p =>
        {
            p.IsSelf.Should().BeTrue();
            p.Hint.Should().Be(Strings.OwnPasswordPrompt);
            p.NewPassword = p.RepeatPassword = "yangi-parol-1";
            await p.SaveAsync();
            p.Error.Should().Be(Strings.CurrentPasswordRequired);

            p.CurrentPassword = "xato-parol";
            await p.SaveAsync();
            p.Error.Should().Be(Strings.CurrentPasswordWrong, "server: joriy parol noto'g'ri");
            p.CurrentPassword.Should().BeEmpty();

            p.CurrentPassword = _password;
            p.NewPassword = p.RepeatPassword = "1234567";
            await p.SaveAsync();
            p.Error.Should().Be(Strings.PasswordTooShort);

            p.NewPassword = "yangi-parol-1";
            p.RepeatPassword = "yangi-parol-2";
            await p.SaveAsync();
            p.Error.Should().Be(Strings.PasswordsDiffer);
            p.Changed.Should().BeFalse();

            p.RepeatPassword = "yangi-parol-1";
            await p.SaveAsync();
            p.Error.Should().BeNull();
            p.Changed.Should().BeTrue();
        };
        await self.SetPasswordCommand.ExecuteAsync(null);
        vm.Info.Should().Be(Strings.PasswordChanged("admin"));
        await FluentActions.Awaiting(() => ApiAsync("admin", "yangi-parol-1", "pc-2")).Should().NotThrowAsync();
        vm.Error.Should().BeNull("joriy sessiya ochiq qoladi");
    }

    [AvaloniaFact]
    public async Task Terminals_are_read_only_with_details_status_and_drift()
    {
        var vm = await PageAsync();
        vm.HasNoTerminals.Should().BeTrue();

        var desktop = new ServerClient("http://localhost", _apiKey, await _server.AdminHttpAsync(_apiKey)); // B4 (1b): admin sessiyasi
        var code = (await desktop.CreateJoinCodeAsync(_installation, ClientKind.Agent)).Code;
        var joined = await new ServerClient("http://localhost", null, _server.CreateClient()).JoinAsync(_installation, code, "Agent (1-zavod)", ClientKind.Agent);
        var agent = _server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, joined.ApiKey);
        (await agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>
        {
            new("SN-IN-0001", "Kirish", TerminalMode.In, true, "DS-K1T343MX", null, "192.0.2.10"),
            new("SN-OUT-0002", "Chiqish", TerminalMode.Out, false),
        }, Api.Json)).EnsureSuccessStatusCode();
        var seen = new DateTimeOffset(2026, 10, 12, 7, 55, 0, TimeSpan.FromHours(5));
        (await agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus, new List<TerminalStatusV2Dto>
        {
            new("SN-IN-0001", true, seen, null, 12, 9, 95, Guid.NewGuid()),
            new("SN-OUT-0002", false, seen.AddHours(-2), "timeout", 3, 0, null, Guid.NewGuid()),
        }, Api.Json)).EnsureSuccessStatusCode();

        await vm.OnNudge(new SyncNudge(SyncTopic.Terminals));
        vm.HasNoTerminals.Should().BeFalse();
        vm.Terminals.Select(t => t.Title).Should().Equal("Chiqish", "Kirish");
        var kirish = vm.Terminals.Single(t => t.Title == "Kirish");
        kirish.Details.Should().Be("DS-K1T343MX · SN-IN-0001 · 192.0.2.10");
        (kirish.IsOnline, kirish.StateText).Should().Be((true, Strings.TerminalOnline));
        kirish.StatusText.Should().Contain(Strings.TerminalSeen(seen)).And.Contain(Strings.TerminalUsers(12, 9)).And.Contain("Agent (1-zavod)");
        (kirish.DriftText, kirish.DriftWarn).Should().Be((Strings.TerminalDrift(95), true));
        var chiqish = vm.Terminals.Single(t => t.Title == "Chiqish");
        (chiqish.IsOnline, chiqish.HasDrift).Should().Be((false, false));
        chiqish.StatusText.Should().Contain(Strings.TerminalDisabledMark);
    }

    [AvaloniaFact]
    public async Task Server_section_shows_addresses_and_state()
    {
        var vm = await PageAsync();
        vm.GlobalUrl.Should().Be("https://oylik.example");
        vm.LocalUrl.Should().Be(Strings.NotSet);
        vm.DeviceName.Should().Be("admin-pc");
        vm.InstallationIdText.Should().NotBe("—");
        vm.ServerStateText.Should().Be(Strings.ServerOnline);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        condition().Should().BeTrue();
    }
}

/// <summary>B2.5: Sozlamalar sahifasi 3 tilda — eng uzun matnlar kesilmaydi, gorizontal scroll yo'q.</summary>
public sealed class V2SettingsLayoutTests : IDisposable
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
    public async Task Longest_texts_fit(string lang)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        var now = new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.FromHours(5));
        var routes = new Dictionary<string, object>
        {
            [ApiV2.Routes.Settings] = new SettingsDto("Namuna ishlab chiqarish va savdo mas'uliyati cheklangan jamiyati", 26, 8, true,
                new SettingsPolicyDto(15, OvertimeMode.HourlyRate, null, 99_999_999, 95, 75), "v"),
            [ApiV2.Routes.Branches] = Enumerable.Range(1, 3).Select(i => new BranchDto(Guid.NewGuid(), $"{i}-tarmoq — Toshkent viloyati, Yangiyo'l tumani sanoat zonasi", i, "v")).ToList(),
            [ApiV2.Routes.Schedules] = new List<ScheduleDto>
            {
                new(Core.Domain.WorkSchedule.SampleDailyId, "Sutkalik 08:00–08:00, kun ora", ScheduleKind.Cycle, "08:00", 1440, 120, [], 1, 1, true, "v"),
                new(Guid.NewGuid(), "Kechki smena (ombor va yuklash-tushirish bo'limi uchun maxsus jadval)", ScheduleKind.Weekly, "23:45", 735, 105,
                    [1, 2, 3, 4, 5, 6, 7], 0, 0, false, "v"),
            },
            [ApiV2.Routes.Users] = Enum.GetValues<UserRole>().Select((r, i) => new UserDto(i == 0 ? SelfId : Guid.NewGuid(),
                $"login_juda_uzun_{i}_buxgalteriya", "Баходир ака Алишер ўғли Жамшидов-Бекзодов", r, i != 2, now, "v")).ToList(),
            [ApiV2.Routes.Sessions] = Enumerable.Range(0, 12).Select(i => new SessionDto(Guid.NewGuid(), SelfId, "x", "pc", now, now, now)).ToList(),
            [ApiV2.Routes.AdminKeys] = new List<ApiKeyDto>(
            [
                new(Guid.NewGuid(), "BUXGALTERIYA-KOMPYUTERI-01 (asosiy ofis, 2-qavat, bosh hisobchi xonasi)", ClientKind.Desktop, now, now, false, true),
                new(Guid.NewGuid(), "Agent (ishlab chiqarish sexi, 2-zavod kompyuteri, terminal yonida)", ClientKind.Agent, now, null, false, false),
                new(Guid.NewGuid(), "Eski noutbuk (o'g'irlangan, 2026-yil oktyabr)", ClientKind.Desktop, now, now, true, false),
                // 0.3.5: ko'p bekor qilingan (qayta ulanishlar tarixi) — yig'ilgan guruh ochiq holda ham sig'adi
                ..Enumerable.Range(1, 6).Select(i => new ApiKeyDto(Guid.NewGuid(),
                    $"BUXGALTERIYA-KOMPYUTERI-0{i} (agent) — eski ulanish, qayta o'rnatishdan oldin", i % 2 == 0 ? ClientKind.Agent : ClientKind.Desktop,
                    now.AddDays(-i), now.AddDays(-i), true, false)),
            ]),
            [ApiV2.Routes.Terminals] = new List<TerminalViewDto>
            {
                new(new TerminalConfigDto("FX1234567890ABCDEF", "Asosiy kirish eshigi (ma'muriy bino, 1-qavat, qorovulxona yonida)", TerminalMode.Button, false,
                        "DS-K1T343MX-ENGLISH-ULTRA", null, "192.0.2.254"),
                    new TerminalStatusV2Dto("FX1234567890ABCDEF", false, now, "timeout", 99_999, 99_999, -3599, Guid.NewGuid()),
                    Guid.NewGuid(), "Agent (ishlab chiqarish sexi, 2-zavod kompyuteri)", now),
            },
        };
        var server = ServerSettings.Create("http://192.0.2.200:5000", "https://oylik.example.com", "k", Guid.NewGuid(),
            deviceName: "BUXGALTERIYA-KOMPYUTERI-01");
        var vm = new SettingsPageViewModel(new FakeApi(routes), () => null, server: server, selfUserId: SelfId,
            zone: TimeZoneInfo.CreateCustomTimeZone("UZ+5", TimeSpan.FromHours(5), "UZ+5", "UZ+5"));
        await vm.LoadAsync();
        vm.Error.Should().BeNull();
        vm.Users.Should().HaveCount(Enum.GetValues<UserRole>().Length);
        // 0.3.5: telefonlar (FakeApi'da KeyApi yo'q — karta qo'lda ko'rsatiladi): uzun nomlar, ko'p uzilgan, terminal qatorlari ko'rinmaydi
        vm.ShowDevices(
        [
            new(Guid.NewGuid(), "Terminal (ko'chirilgan)", now, null, true, IsTerminal: true),
            ..Enumerable.Range(1, 3).Select(i => new DeviceDto(Guid.NewGuid(), $"Qorovul-{i} — Samsung Galaxy A54 (asosiy darvoza, tungi smena posti)", now, now, true)),
            ..Enumerable.Range(4, 5).Select(i => new DeviceDto(Guid.NewGuid(), $"Qorovul-{i} — eski telefon (almashtirilgan, ekrani singan, 2026-yil)", now, now, false)),
        ]);
        (vm.Devices.Count, vm.InactiveDevices.Count, vm.RevokedComputers.Count).Should().Be((3, 5, 7));
        vm.ShowInactiveDevices = true;
        vm.ShowRevokedComputers = true;

        var page = new SettingsPage { DataContext = vm };
        _window = new Window { Content = new Border { Margin = new Thickness(232, 0, 0, 0), Child = page }, Width = 1366, Height = 768 };
        _window.Show();
        page.FindControl<Border>("PhonesCard")!.IsVisible = true;
        for (var i = 0; i < 3; i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
        }

        var scroller = page.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "Scroller");
        scroller.Extent.Width.Should().BeLessThanOrEqualTo(scroller.Viewport.Width + 0.5, $"{lang}: gorizontal scroll yo'q");

        var checkedBlocks = 0;
        foreach (var tb in page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
        {
            if (tb.FindAncestorOfType<TextBox>() is not null)
                continue;
            if (tb.TextWrapping == Avalonia.Media.TextWrapping.NoWrap)
                Measure.TextWidth(tb.Text!, tb.FontSize, tb.FontWeight)
                    .Should().BeLessThanOrEqualTo(tb.Bounds.Width - tb.Padding.Left - tb.Padding.Right + 0.5, $"{lang}: «{tb.Text}»");
            foreach (var parent in tb.GetVisualAncestors().OfType<Control>())
            {
                if (parent.ClipToBounds is false && parent is not (ComboBox or Button or Border { Classes.Count: > 0 }))
                    continue;
                var right = tb.TranslatePoint(new Point(tb.Bounds.Width, 0), parent)!.Value.X;
                right.Should().BeLessThanOrEqualTo(parent.Bounds.Width + 0.5, $"{lang}: «{tb.Text}» {parent.GetType().Name} ichida");
                if (parent is ScrollViewer)
                    break;
            }
            checkedBlocks++;
        }
        checkedBlocks.Should().BeGreaterThan(60);

        // B4 (1h): «Bekor qilish» faqat faol, joriy bo'lmagan kalitda
        page.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ComputersList").GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible).Should().ContainSingle().Which.Content.Should().Be(Strings.RevokeComputer);

        // 0.3.5: ochiq guruhlar ko'rinadi (qatorlari tugmasiz), sarlavha soni bilan; terminal qatori telefon ro'yxatida yo'q
        ItemsControl List(string name) => page.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == name);
        foreach (var (list, rows) in new[] { ("RevokedComputersList", 7), ("InactiveDevicesList", 5), ("DevicesList", 3) })
        {
            List(list).IsEffectivelyVisible.Should().BeTrue($"{lang}: {list}");
            List(list).GetVisualDescendants().OfType<TextBlock>()
                .Count(t => t.IsEffectivelyVisible && t.Text is { Length: > 0 } text
                            && text == ((t.DataContext as DeviceRowV2)?.Name ?? (t.DataContext as ComputerRowV2)?.Name))
                .Should().Be(rows, $"{lang}: {list} qatorlari (nom matni)");
        }
        foreach (var list in new[] { "RevokedComputersList", "InactiveDevicesList" })
            List(list).GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Should().BeEmpty($"{lang}: {list} — tugmasiz");
        page.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RevokedComputersToggle").Content
            .Should().Be("▾ " + Strings.RevokedComputersGroup(7));
        page.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "InactiveDevicesToggle").Content
            .Should().Be("▾ " + Strings.InactiveDevicesGroup(5));
        page.GetVisualDescendants().OfType<TextBlock>().Should().NotContain(t => t.Text == "Terminal (ko'chirilgan)");
    }

    private static readonly Guid SelfId = Guid.NewGuid();

    private sealed class FakeApi(Dictionary<string, object> routes) : IOylikApi
    {
        public UserSession? Session => null;
        public ApiState State => ApiState.Online;
        public event Action? SessionExpired { add { } remove { } }
        public event Action<ApiState>? StateChanged { add { } remove { } }
        public event Action<SyncNudge>? Nudged { add { } remove { } }
        public event Action<RealtimeState>? RealtimeChanged { add { } remove { } }

        public Task<T> GetAsync<T>(string path, CancellationToken ct = default) => Task.FromResult((T)routes[path]);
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
