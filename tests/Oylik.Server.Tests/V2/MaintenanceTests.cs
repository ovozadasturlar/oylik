using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (4b-B): <c>admin maintenance on|off</c> — yozuvlar 503 + Retry-After autentifikatsiyadan OLDIN (telefon 401/4xx olmaydi), istisnolar
/// ro'yxati (<see cref="MaintenanceMode.Allowed"/>) o'tadi, o'qish ishlaydi; o'chirilgach navbatdagi telefon voqeasi yetib keladi.
/// </summary>
public abstract class MaintenanceScenarios : IAsyncLifetime
{
    protected TestServer Server = null!;
    private readonly List<HubConnection> _hubs = [];
    private HttpClient _desktop = null!;
    private Guid _installation;
    private string _mainKey = "";
    private string _password = "";

    /// <summary>Testlar uchun: kesh yo'q (CLI o'zgarishi darhol), fon tekshiruvi har soniya.</summary>
    protected static readonly Dictionary<string, string> FastSettings = new()
    {
        [MaintenanceMode.CacheSecondsSetting] = "0",
        [MaintenanceMode.PollSecondsSetting] = "1",
    };

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer(IReadOnlyDictionary<string, string> settings);

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        if (CreateServer(FastSettings) is not { } server)
            return;
        await StartAsync(server);
    }

    private async Task StartAsync(TestServer server)
    {
        Server = server;
        var (desktop, id, key, password) = await Server.RegisterV2Async("Sinov korxona");
        (_desktop, _installation, _mainKey, _password) = (desktop, id, key, password);
    }

    public async Task DisposeAsync()
    {
        foreach (var hub in _hubs)
            await hub.DisposeAsync();
        if (Server is null)
            return;
        Server.Dispose();
        await CleanupAsync();
    }

    private async Task<string> CliAsync(params string[] args)
    {
        using var scope = Server.Services.CreateScope();
        var output = new StringWriter();
        var code = await AdminCli.RunAsync(["admin", "maintenance", .. args], scope.ServiceProvider.GetRequiredService<ServerDb>(), Server.Clock, output);
        code.Should().Be(AdminCli.Ok, output.ToString());
        return output.ToString();
    }

    private static async Task ShouldBeMaintenanceAsync(HttpResponseMessage res, string because)
    {
        res.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, because);
        res.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(MaintenanceMode.RetryAfterSeconds), because);
        (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(ProblemCodes.Maintenance, because);
    }

    private static HttpRequestMessage Request(string method, string path) =>
        new(new HttpMethod(method), path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

    private async Task<HubConnection> HubAsync(string key)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(Server.Server.BaseAddress, Api.Routes.SyncHub), o =>
            {
                o.HttpMessageHandlerFactory = _ => Server.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(key);
            })
            .Build();
        _hubs.Add(hub);
        await hub.StartAsync();
        return hub;
    }

    /// <summary>Bloklanadigan yozuvlar — telefon v1, agent (v1 va v2), desktop v2, ro'yxat va bootstrap, juftlash kodi.</summary>
    private static readonly (string Method, string Path, string Who)[] Blocked =
    [
        ("POST", Api.Routes.Events, "telefon/agent v1 voqealar"),
        ("POST", Api.Routes.VoidEvent(Guid.NewGuid()), "telefon BEKOR"),
        ("POST", Api.Routes.PairDevice, "telefon juftlash"),
        ("PUT", Api.Routes.Employees, "agent/desktop v1 xodimlar"),
        ("PUT", Api.Routes.EmployeeFace(Guid.NewGuid()), "agent v1 yuz"),
        ("PUT", Api.Routes.TerminalStatus, "agent v1 holat"),
        ("POST", Api.Routes.TerminalCommands, "desktop v1 buyruq"),
        ("POST", Api.Routes.TerminalCommandResult(Guid.NewGuid()), "agent buyruq natijasi"),
        ("POST", ApiV2.Routes.TerminalTaps, "agent v2 tanishlar"),
        ("POST", ApiV2.Routes.TerminalStatus, "agent v2 holat"),
        ("PUT", ApiV2.Routes.Terminals, "agent v2 terminallar"),
        ("POST", ApiV2.Routes.TerminalCommands, "desktop v2 buyruq"),
        ("PUT", ApiV2.Routes.EmployeeFace(Guid.NewGuid()), "desktop v2 yuz"),
        ("POST", ApiV2.Routes.Employees, "desktop v2 xodim"),
        ("DELETE", ApiV2.Routes.Employee(Guid.NewGuid()), "desktop v2 xodim o'chirish"),
        ("POST", ApiV2.Routes.Periods, "desktop v2 oy"),
        ("PATCH", ApiV2.Routes.Line(Guid.NewGuid(), Guid.NewGuid()), "desktop v2 katak"),
        ("PUT", ApiV2.Routes.Settings, "desktop v2 sozlamalar"),
        ("POST", ApiV2.Routes.AttendanceEvents, "desktop v2 qo'lda voqea"),
        ("POST", ApiV2.Routes.Import, "desktop v2 Excel import"),
        ("POST", Api.Routes.PairingCodes(Guid.NewGuid()), "telefon QR kodi"),
        ("POST", Api.Routes.DeactivateDevice(Guid.NewGuid()), "telefonni uzish"),
        ("POST", Api.Routes.Installations, "yangi o'rnatma ro'yxati"),
        ("POST", ApiV2.Routes.AdminBootstrap, "bootstrap"),
    ];

    /// <summary>Har istisno uchun namuna so'rov (kalitsiz) — <see cref="MaintenanceMode.Allowed"/> bilan bir xil nomlar.</summary>
    private static readonly Dictionary<string, (string Method, string Path)[]> AllowedSamples = new()
    {
        ["login"] = [("POST", ApiV2.Routes.Login)],
        ["logout"] = [("POST", ApiV2.Routes.Logout)],
        ["join"] = [("POST", Api.Routes.JoinInstallation)],
        ["join-codes"] = [("POST", Api.Routes.JoinCodes(Guid.NewGuid()))],
        ["import-legacy"] = [("POST", ApiV2.Routes.ImportLegacy)],
        ["admin-keys"] = [("POST", ApiV2.Routes.RevokeKey(Guid.NewGuid()))],
        ["users"] = [("POST", ApiV2.Routes.Users), ("PATCH", ApiV2.Routes.User(Guid.NewGuid())), ("POST", ApiV2.Routes.UserPassword(Guid.NewGuid()))],
        ["sessions"] = [("DELETE", ApiV2.Routes.Session(Guid.NewGuid()))],
        ["void-event"] = [("POST", ApiV2.Routes.VoidEvent(Guid.NewGuid()))],
    };

    protected async Task Cli_shows_turns_on_and_off_persists_and_audits_each_installation()
    {
        var (_, other, _, _) = await Server.RegisterV2Async("Ikkinchi korxona");
        (await CliAsync()).Should().Contain("o'chiq");

        var on = await CliAsync("on");
        on.Should().Contain("YOQIQ").And.Contain("login").And.Contain("join-codes");
        (await CliAsync()).Should().Contain("YOQIQ", "bayroq bazada");
        (await CliAsync("on")).Should().Contain("allaqachon yoqiq");
        Server.Clock.Advance(TimeSpan.FromMinutes(5));
        (await CliAsync("off")).Should().Contain("o'chiq");

        using var scope = Server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        foreach (var installation in new[] { _installation, other })
        {
            var audit = await db.AuditLog.AsNoTracking()
                .Where(a => a.InstallationId == installation && a.Entity == "Server" && a.Field == "Maintenance").OrderBy(a => a.Id).ToListAsync();
            audit.Select(a => $"{a.OldValue}->{a.NewValue}").Should().Equal(["off->on", "on->off"], "takroriy «on» audit qilinmaydi");
            audit.Should().OnlyContain(a => a.Machine == AdminCli.Machine);
        }

        using var bad = Server.Services.CreateScope();
        var output = new StringWriter();
        (await AdminCli.RunAsync(["admin", "maintenance", "yoq"], bad.ServiceProvider.GetRequiredService<ServerDb>(), Server.Clock, output))
            .Should().Be(AdminCli.Usage);
    }

    protected async Task Phone_writes_get_503_before_auth_and_queued_event_arrives_after_off()
    {
        var employee = TestServer.Employee("Sinov Xodim") with { TabelNo = "1" };
        await TestServer.PutEmployeesAsync(_desktop, employee);
        var (phone, _) = await Server.PairAsync(_desktop, _installation);
        var queued = new AttendanceEventDto(Guid.NewGuid(), employee.Id, AttendanceType.In, Server.Clock.GetUtcNow(), null);

        await CliAsync("on");

        await ShouldBeMaintenanceAsync(await phone.PostAsJsonAsync(Api.Routes.Events, new[] { queued }, Api.Json), "telefon voqeasi");
        await ShouldBeMaintenanceAsync(await phone.PostAsync(Api.Routes.VoidEvent(queued.Id), JsonContent.Create(new VoidEventRequest("x"), options: Api.Json)), "telefon BEKOR");
        await ShouldBeMaintenanceAsync(await Server.Bearer("yaroqsiz-token").PostAsJsonAsync(Api.Routes.Events, new[] { queued }, Api.Json),
            "autentifikatsiyadan oldin — yaroqsiz token ham 401 emas, 503 oladi");
        (await phone.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK, "o'qish ishlaydi");
        (await phone.GetAsync(Api.Routes.Events + "?sinceSeq=0")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Server.CreateClient().GetAsync(Api.Routes.Health)).StatusCode.Should().Be(HttpStatusCode.OK);

        await CliAsync("off");

        var res = await phone.PostAsJsonAsync(Api.Routes.Events, new[] { queued }, Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        (await res.Content.ReadFromJsonAsync<PostEventsResponse>(Api.Json))!.Accepted.Should().Equal(queued.Id);
    }

    protected async Task Every_write_outside_the_list_gets_503_and_none_without_maintenance()
    {
        var client = Server.CreateClient();
        foreach (var (method, path, who) in Blocked)
            (await client.SendAsync(Request(method, path))).StatusCode.Should().NotBe(HttpStatusCode.ServiceUnavailable, $"rejim o'chiq: {who}");

        await CliAsync("on");

        foreach (var (method, path, who) in Blocked)
            await ShouldBeMaintenanceAsync(await client.SendAsync(Request(method, path)), $"{method} {path} ({who})");
    }

    protected async Task Each_allowed_entry_passes_and_list_is_exactly_the_agreed_one()
    {
        MaintenanceMode.Allowed.Select(a => a.Name).Should().BeEquivalentTo(
            ["login", "logout", "join", "join-codes", "import-legacy", "admin-keys", "users", "sessions", "void-event"],
            "ro'yxat oy bilan kelishilgan (runbook §6–§10, yo'riqnoma §1.7 (4)); o'zgarsa — ongli ravishda, testi bilan");
        AllowedSamples.Keys.Should().BeEquivalentTo(MaintenanceMode.Allowed.Select(a => a.Name), "har bandga namuna so'rov");

        await CliAsync("on");

        var client = Server.CreateClient();
        foreach (var (name, samples) in AllowedSamples)
            foreach (var (method, path) in samples)
                (await client.SendAsync(Request(method, path))).StatusCode.Should().NotBe(HttpStatusCode.ServiceUnavailable, $"{name}: {method} {path}");
        // Yaqin, lekin ro'yxatda yo'q yo'llar
        await ShouldBeMaintenanceAsync(await client.SendAsync(Request("POST", Api.Routes.PairingCodes(Guid.NewGuid()))), "pairing-codes — join-codes emas");
        await ShouldBeMaintenanceAsync(await client.SendAsync(Request("POST", Api.Routes.Installations + "/join-codes")), "Id'siz");
    }

    protected async Task Runbook_steps_work_during_maintenance()
    {
        await CliAsync("on");

        // §8: admin kiradi, hisob yaratadi, parolini almashtiradi
        var (admin, login) = await Server.LoginV2Async(_mainKey, "admin", _password);
        (await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("bux", "Buxgalter", UserRole.Buxgalter, "parol-1234"), Api.Json))
            .IsSuccessStatusCode.Should().BeTrue();
        (await admin.PostAsJsonAsync(ApiV2.Routes.UserPassword(login.User.Id), new SetPasswordRequest("yangi-parol-99", _password), Api.Json))
            .IsSuccessStatusCode.Should().BeTrue();
        (await admin.GetAsync(ApiV2.Routes.Periods)).StatusCode.Should().Be(HttpStatusCode.OK, "o'qish");

        // §9–§10: ulanish kodi (agent), JOIN, eski kalitni bekor qilish
        var codeRes = await admin.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json);
        codeRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var code = (await codeRes.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = await Server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(_installation, code, "Agent-PC", ClientKind.Agent), Api.Json);
        join.StatusCode.Should().Be(HttpStatusCode.OK);
        var agentKey = (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
        var agent = Server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, agentKey);
        (await agent.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK, "agent tabel ↔ ism tekshiruvi (GET)");
        await ShouldBeMaintenanceAsync(await agent.PutAsJsonAsync(ApiV2.Routes.Terminals,
            new[] { new TerminalConfigDto("SN-1", "Kirish", TerminalMode.Auto, true) }, Api.Json), "agent PUT terminals — keyin");
        var agentId = (await admin.GetFromJsonAsync<List<ApiKeyDto>>(ApiV2.Routes.AdminKeys, Api.Json))!.Single(k => k.Name == "Agent-PC").Id;
        (await admin.PostAsync(ApiV2.Routes.RevokeKey(agentId), null)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Hub ulanadi (yo'li /api dan tashqarida)
        (await HubAsync(_mainKey)).State.Should().Be(HubConnectionState.Connected);

        (await admin.PostAsync(ApiV2.Routes.Logout, null)).IsSuccessStatusCode.Should().BeTrue();
    }

    /// <summary>
    /// Yo'riqnoma §1.7 (4): rejim yoqiq paytda buxgalter yaqin takrorning merge nusxasini v2 orqali bekor qiladi. Gate faqat 503 ni
    /// o'tkazadi — rol tekshiruvi o'zgarmaydi (Rahbar 403). Boshqa davomat yozuvlari (qo'lda qo'shish, v1 telefon voqeasi va bekor
    /// qilish) va bekor qilish yo'liga o'xshash, lekin aynan shu shaklda bo'lmagan yo'llar 503 da qoladi.
    /// </summary>
    protected async Task Bux_voids_event_during_maintenance_other_attendance_writes_stay_blocked()
    {
        const string reason = "o'tkazishda takror (A10)";
        var employee = TestServer.Employee("Sinov Xodim") with { TabelNo = "1" };
        await TestServer.PutEmployeesAsync(_desktop, employee);
        var (phone, _) = await Server.PairAsync(_desktop, _installation);
        var merged = new AttendanceEventDto(Guid.NewGuid(), employee.Id, AttendanceType.In, Server.Clock.GetUtcNow(), null);
        (await phone.PostAsJsonAsync(Api.Routes.Events, new[] { merged }, Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        var (admin, _) = await Server.LoginV2Async(_mainKey, "admin", _password);
        foreach (var (login, role) in new[] { ("bux", UserRole.Buxgalter), ("rahbar", UserRole.Rahbar) })
            (await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest(login, "Sinov " + login, role, "parol-1234"), Api.Json))
                .IsSuccessStatusCode.Should().BeTrue();
        var (bux, _) = await Server.LoginV2Async(_mainKey, "bux", "parol-1234");
        var (rahbar, _) = await Server.LoginV2Async(_mainKey, "rahbar", "parol-1234");

        await CliAsync("on");

        // Boshqa davomat yozuvlari — 503 (haqiqiy token bilan ham)
        await ShouldBeMaintenanceAsync(await bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(employee.Id, AttendanceType.Out, Server.Clock.GetUtcNow()), Api.Json), "v2 qo'lda qo'shish");
        await ShouldBeMaintenanceAsync(await phone.PostAsJsonAsync(Api.Routes.Events,
            new[] { merged with { Id = Guid.NewGuid(), Type = AttendanceType.Out } }, Api.Json), "v1 telefon voqeasi");
        await ShouldBeMaintenanceAsync(await phone.PostAsJsonAsync(Api.Routes.VoidEvent(merged.Id), new VoidEventRequest(reason), Api.Json),
            "v1 bekor qilish (telefon o'z voqeasini)");
        await ShouldBeMaintenanceAsync(await bux.PostAsJsonAsync(ApiV2.Routes.VoidEvent(merged.Id) + "/extra", new VoidEventRequest(reason), Api.Json),
            "ortiqcha segment");
        await ShouldBeMaintenanceAsync(await bux.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents + "/takror/void", new VoidEventRequest(reason), Api.Json),
            "Id guid emas");
        await ShouldBeMaintenanceAsync(await bux.PostAsJsonAsync($"{ApiV2.Routes.AttendanceEvents}/{merged.Id}", new VoidEventRequest(reason), Api.Json),
            "void'siz");

        // Rol tekshiruvi o'zgarmaydi: Rahbar — 403, 503 emas
        var denied = await rahbar.PostAsJsonAsync(ApiV2.Routes.VoidEvent(merged.Id), new VoidEventRequest(reason), Api.Json);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(ProblemCodes.NoPermission);

        // Buxgalter bekor qiladi
        var res = await bux.PostAsJsonAsync(ApiV2.Routes.VoidEvent(merged.Id), new VoidEventRequest(reason), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, "§1.7 (4) rejim yoqiq paytda");
        (await res.Content.ReadFromJsonAsync<EventV2Dto>(Api.Json))!.Should().Match<EventV2Dto>(e => e.IsVoided && e.VoidReason == reason);

        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            (await db.Events.AsNoTracking().SingleAsync(e => e.Id == merged.Id)).Should()
                .Match<AttendanceEvent>(e => e.IsVoided && e.VoidReason == reason);
            (await db.Events.AsNoTracking().CountAsync(e => e.InstallationId == _installation)).Should().Be(1, "503 olgan yozuvlar saqlanmagan");
        }
        var audit = (await bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?employeeId={employee.Id}", Api.Json))!;
        audit.Items.Should().ContainSingle(a => a.Action == "AttendanceEvent.Voided").Which.UserLogin.Should().Be("bux");
    }

    protected async Task Cli_revoked_key_hub_connection_is_aborted_within_seconds()
    {
        var admin = await Server.AdminAsync(_desktop);
        var codeRes = await admin.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(ClientKind.Desktop), Api.Json);
        var code = (await codeRes.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = await Server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(_installation, code, "Kassa-PC"), Api.Json);
        var otherKey = (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
        var other = await HubAsync(otherKey);
        var main = await HubAsync(_mainKey);
        var closed = new TaskCompletionSource();
        other.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };

        // CLI (alohida jarayon) kabi: to'g'ridan bazada — API'dagi AbortKeys chaqirilmaydi
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var id = await db.ApiKeys.Where(k => k.InstallationId == _installation && k.Name == "Kassa-PC").Select(k => k.Id).SingleAsync();
            await ApiKeyAuth.RevokeAsync(db, [id], Server.Clock.GetUtcNow());
            await db.SaveChangesAsync();
        }

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10)); // fon tekshiruvi (1 s) bekor qilingan kalitni topadi
        main.State.Should().Be(HubConnectionState.Connected, "boshqa kalit tegilmaydi");
    }

    protected async Task Cached_flag_is_picked_up_without_restart()
    {
        // Sukut keshi (5 s) va fon tekshiruvi — CLI o'zgarishi qayta ishga tushirmasdan bir necha soniyada amalga oshadi
        Server.Dispose();
        await CleanupAsync();
        if (CreateServer(new Dictionary<string, string> { [MaintenanceMode.PollSecondsSetting] = "1" }) is not { } server)
            return;
        await StartAsync(server);
        var client = Server.CreateClient();
        (await client.SendAsync(Request("POST", Api.Routes.Events))).StatusCode.Should().NotBe(HttpStatusCode.ServiceUnavailable);

        await CliAsync("on");

        var deadline = DateTime.UtcNow.AddSeconds(15);
        HttpStatusCode status;
        do
        {
            status = (await client.SendAsync(Request("POST", Api.Routes.Events))).StatusCode;
            if (status == HttpStatusCode.ServiceUnavailable)
                break;
            await Task.Delay(250);
        }
        while (DateTime.UtcNow < deadline);
        status.Should().Be(HttpStatusCode.ServiceUnavailable, "kesh eskirgach (≤ 5 s) bazadan qayta o'qiladi");
    }
}

public sealed class MaintenanceTests : MaintenanceScenarios
{
    protected override TestServer CreateServer(IReadOnlyDictionary<string, string> settings) => new() { Settings = settings };

    [Fact] public Task Cli_shows_turns_on_and_off_persists_and_audits_each_installation_() => Cli_shows_turns_on_and_off_persists_and_audits_each_installation();
    [Fact] public Task Phone_writes_get_503_before_auth_and_queued_event_arrives_after_off_() => Phone_writes_get_503_before_auth_and_queued_event_arrives_after_off();
    [Fact] public Task Every_write_outside_the_list_gets_503_and_none_without_maintenance_() => Every_write_outside_the_list_gets_503_and_none_without_maintenance();
    [Fact] public Task Each_allowed_entry_passes_and_list_is_exactly_the_agreed_one_() => Each_allowed_entry_passes_and_list_is_exactly_the_agreed_one();
    [Fact] public Task Runbook_steps_work_during_maintenance_() => Runbook_steps_work_during_maintenance();
    [Fact] public Task Bux_voids_event_during_maintenance_other_attendance_writes_stay_blocked_() => Bux_voids_event_during_maintenance_other_attendance_writes_stay_blocked();
    [Fact] public Task Cli_revoked_key_hub_connection_is_aborted_within_seconds_() => Cli_revoked_key_hub_connection_is_aborted_within_seconds();
    [Fact] public Task Cached_flag_is_picked_up_without_restart_() => Cached_flag_is_picked_up_without_restart();
}

/// <summary>Xuddi shu ssenariylar PostgreSQL'da — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class MaintenancePostgresTests : MaintenanceScenarios
{
    private string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer(IReadOnlyDictionary<string, string> settings)
    {
        if (string.IsNullOrWhiteSpace(Admin))
            return null;
        _database = "oylik_test_" + Guid.NewGuid().ToString("N");
        return new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString) { Settings = settings };
    }

    protected override async Task CleanupAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact] public Task Cli_shows_turns_on_and_off_persists_and_audits_each_installation_() => Cli_shows_turns_on_and_off_persists_and_audits_each_installation();
    [PostgresFact] public Task Phone_writes_get_503_before_auth_and_queued_event_arrives_after_off_() => Phone_writes_get_503_before_auth_and_queued_event_arrives_after_off();
    [PostgresFact] public Task Every_write_outside_the_list_gets_503_and_none_without_maintenance_() => Every_write_outside_the_list_gets_503_and_none_without_maintenance();
    [PostgresFact] public Task Each_allowed_entry_passes_and_list_is_exactly_the_agreed_one_() => Each_allowed_entry_passes_and_list_is_exactly_the_agreed_one();
    [PostgresFact] public Task Runbook_steps_work_during_maintenance_() => Runbook_steps_work_during_maintenance();
    [PostgresFact] public Task Bux_voids_event_during_maintenance_other_attendance_writes_stay_blocked_() => Bux_voids_event_during_maintenance_other_attendance_writes_stay_blocked();
    [PostgresFact] public Task Cli_revoked_key_hub_connection_is_aborted_within_seconds_() => Cli_revoked_key_hub_connection_is_aborted_within_seconds();
    [PostgresFact] public Task Cached_flag_is_picked_up_without_restart_() => Cached_flag_is_picked_up_without_restart();
}
