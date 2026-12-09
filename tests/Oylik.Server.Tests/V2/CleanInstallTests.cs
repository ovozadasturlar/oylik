using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Data.Sync;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// Toza o'rnatish (docs/toza-ornatish.md): o'sha bazada yangi o'rnatma. K — <c>admin revoke-keys</c> eski o'rnatmaning kalitlari,
/// telefonlari va sessiyalarini bekor qiladi (faqat o'sha o'rnatma; --dry-run — faqat sanaydi); <c>admin list</c> faol telefonlar va
/// agent kalitining oxirgi ko'rinishini ko'rsatadi. Eski o'rnatmadagi terminal seriyasi yangi o'rnatmaga xalaqit bermaydi — tanishlar
/// (o'sha SerialNo bilan ham) faqat yangisiga, eski o'rnatmaning terminal qatori, tanishlari va voqealari o'zgarmaydi. SQLite va PostgreSQL.
/// </summary>
public abstract class CleanInstallScenarios : IAsyncLifetime
{
    private TestServer? _server;

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    private TestServer Server => _server!;

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    public Task InitializeAsync()
    {
        _server = CreateServer();
        if (_server is not null)
            _server.Clock.Now = At(13, 10);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _server?.Dispose();
        await CleanupAsync();
    }

    private sealed record Site(Guid Id, string ApiKey, HttpClient Desktop, HttpClient Admin, HttpClient Agent, Guid AgentKeyId);

    private async Task<Site> SiteAsync(string name, string agentName)
    {
        var (desktop, id, apiKey, password) = await Server.RegisterV2Async(name);
        var (admin, _) = await Server.LoginV2Async(apiKey, "admin", password);
        var agent = await AgentAsync(id, apiKey, agentName);
        var agentKeyId = await DbAsync(db => db.ApiKeys.Where(k => k.InstallationId == id && k.Kind == ClientKind.Agent).Select(k => k.Id).SingleAsync());
        return new Site(id, apiKey, desktop, admin, agent, agentKeyId);
    }

    private async Task<HttpClient> AgentAsync(Guid id, string apiKey, string agentName)
    {
        var code = (await new ServerClient("http://localhost", apiKey, await Server.AdminHttpAsync(apiKey)).CreateJoinCodeAsync(id, ClientKind.Agent)).Code;
        var joined = await new ServerClient("http://localhost", null, Server.CreateClient()).JoinAsync(id, code, agentName, ClientKind.Agent);
        var agent = Server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, joined.ApiKey);
        return agent;
    }

    private async Task<T> DbAsync<T>(Func<ServerDb, Task<T>> query)
    {
        using var scope = Server.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ServerDb>());
    }

    private async Task<(int Code, string Output)> CliAsync(params string[] args)
    {
        using var scope = Server.Services.CreateScope();
        var output = new StringWriter();
        var code = await AdminCli.RunAsync(["admin", .. args], scope.ServiceProvider.GetRequiredService<ServerDb>(), Server.Clock, output);
        return (code, output.ToString());
    }

    private static async Task TerminalAsync(HttpClient agent, string serial, Guid deviceId)
    {
        (await agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto> { new(serial, "Kirish", TerminalMode.Auto, true) }, Api.Json))
            .EnsureSuccessStatusCode();
        (await agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus, new List<TerminalStatusV2Dto> { new(serial, true, At(12, 7), null, 2, 1, 0, deviceId) }, Api.Json))
            .EnsureSuccessStatusCode();
    }

    private static async Task<PostTapsResponse> TapsAsync(HttpClient agent, params TapDto[] taps)
    {
        var res = await agent.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, taps.ToList(), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<PostTapsResponse>(Api.Json))!;
    }

    private async Task<EmployeeV2Dto> EmployeeAsync(HttpClient admin, string name)
    {
        var res = await admin.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<EmployeeV2Dto>(Api.Json))!;
    }

    private Task<string> StateOfAsync(Guid installation, string serial) => DbAsync(async db =>
    {
        var t = await db.Terminals.AsNoTracking().SingleAsync(x => x.InstallationId == installation && x.Serial == serial);
        var taps = await db.TerminalTaps.AsNoTracking().Where(x => x.InstallationId == installation).OrderBy(x => x.SerialNo)
            .Select(x => new { x.TerminalSerial, x.SerialNo, x.OccurredAt, x.EventId, x.Result }).ToListAsync();
        var events = await db.Events.AsNoTracking().Where(x => x.InstallationId == installation).OrderBy(x => x.Seq)
            .Select(x => new { x.Id, x.EmployeeId, x.Type, x.OccurredAt, x.DeviceId, x.IsVoided }).ToListAsync();
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            t.Name, t.Mode, t.Enabled, t.OwnerAgentId, t.DeviceId, t.Online, LastSeen = t.LastSeenAt?.UtcTicks, t.UsersCount, t.FacesCount,
            Status = t.StatusAt?.UtcTicks, taps = taps.Select(x => $"{x.TerminalSerial}/{x.SerialNo}/{x.OccurredAt.UtcTicks}/{x.EventId}/{x.Result}"),
            events = events.Select(x => $"{x.Id}/{x.EmployeeId}/{x.Type}/{x.OccurredAt.UtcTicks}/{x.DeviceId}/{x.IsVoided}"),
        });
    });

    protected async Task Same_terminal_serial_in_a_new_installation_leaves_the_old_one_untouched()
    {
        if (_server is null)
            return;
        var device = Guid.NewGuid();
        var old = await SiteAsync("Sinov eski", "Agent eski");
        var oldEmployee = await EmployeeAsync(old.Admin, "Sinov Eski Xodim");
        await TerminalAsync(old.Agent, "SN-S", device);
        TapDto[] Taps(string tabel) => [new("SN-S", 10, At(12, 8), tabel, null), new("SN-S", 11, At(12, 18), tabel, null)];
        (await TapsAsync(old.Agent, Taps(oldEmployee.TabelNo!))).Accepted.Should().HaveCount(2);
        var before = await StateOfAsync(old.Id, "SN-S");

        Server.Clock.Now = At(13, 11);
        var fresh = await SiteAsync("Sinov yangi", "Agent yangi");
        var freshEmployee = await EmployeeAsync(fresh.Admin, "Sinov Yangi Xodim");
        freshEmployee.TabelNo.Should().Be(oldEmployee.TabelNo, "har o'rnatmada tabel 1 dan");
        await TerminalAsync(fresh.Agent, "SN-S", device);
        var r = await TapsAsync(fresh.Agent, Taps(freshEmployee.TabelNo!)); // terminaldan qayta o'qish — o'sha SerialNo va vaqt
        (r.Accepted.Count, r.Duplicate.Count).Should().Be((2, 0), "eski o'rnatmadagi tanish yangisida takror emas");

        (await StateOfAsync(old.Id, "SN-S")).Should().Be(before, "eski o'rnatmaning terminal qatori, tanishlari va voqealari o'zgarmaydi");
        var freshEvents = await DbAsync(db => db.Events.AsNoTracking().Where(e => e.InstallationId == fresh.Id).ToListAsync());
        freshEvents.Should().HaveCount(2).And.OnlyContain(e => e.EmployeeId == freshEmployee.Id && e.DeviceId == device);
        var oldIds = await DbAsync(db => db.Events.AsNoTracking().Where(e => e.InstallationId == old.Id).Select(e => e.Id).ToListAsync());
        freshEvents.Select(e => e.Id).Should().NotIntersectWith(oldIds);
        var owners = await DbAsync(db => db.Terminals.AsNoTracking().Where(t => t.Serial == "SN-S").Select(t => new { t.InstallationId, t.OwnerAgentId }).ToListAsync());
        owners.Select(o => o.OwnerAgentId).Should().OnlyHaveUniqueItems().And.NotContainNulls("har o'rnatmada o'z agenti egasi");
    }

    protected async Task Revoke_keys_closes_one_installation_and_dry_run_changes_nothing()
    {
        if (_server is null)
            return;
        var device = Guid.NewGuid();
        var old = await SiteAsync("Sinov eski", "Agent eski kompyuter");
        await TerminalAsync(old.Agent, "SN-S", device); // terminal qatori (Devices) — telefon emas, bekor qilinmaydi
        var (phone, phoneId) = await Server.PairAsync(old.Desktop, old.Id, "Sinov qorovul telefoni");
        var other = await SiteAsync("Sinov boshqa", "Agent boshqa");
        var (otherPhone, _) = await Server.PairAsync(other.Desktop, other.Id, "Sinov boshqa telefon");
        (await old.Agent.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);
        Server.Clock.Now = At(13, 10, 2);
        var second = await AgentAsync(old.Id, old.ApiKey, "Agent eski ikkinchi");
        (await second.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);

        var (code, output) = await CliAsync("list");
        code.Should().Be(AdminCli.Ok);
        output.Should().Contain("kalitlar: desktop 1, agent 2 · telefon 1 · agent oxirgi ko'rinish 2026-10-13 05:02:00 UTC", "agent kalitlarining eng so'nggisi");
        output.Should().Contain("kalitlar: desktop 1, agent 1 · telefon 1 · agent oxirgi ko'rinish yo'q", "boshqa o'rnatma agenti hali so'rov yubormagan");

        await DbAsync(async db => // kalitsiz (eski) sessiya — kalit bekor qilish uni yopmaydi, revoke-keys yopadi
        {
            var adminId = await db.Users.Where(u => u.InstallationId == old.Id).Select(u => u.Id).FirstAsync();
            db.Sessions.Add(new UserSession
            {
                Id = Guid.NewGuid(), InstallationId = old.Id, UserId = adminId, TokenHash = "sinov-" + Guid.NewGuid().ToString("N"),
                CreatedAt = At(13, 9), ExpiresAt = At(20, 9),
            });
            return await db.SaveChangesAsync();
        });
        var sessions = await DbAsync(db => db.Sessions.CountAsync(s => s.InstallationId == old.Id && s.RevokedAt == null));
        sessions.Should().BeGreaterThan(0);
        var dry = await CliAsync("revoke-keys", "--installation", old.Id.ToString(), "--dry-run");
        dry.Code.Should().Be(AdminCli.Ok);
        dry.Output.Should().Contain($"kompyuter kaliti 1, agent kaliti 2, telefon 1, sessiya {sessions}").And.Contain("Hech narsa o'zgarmadi");
        (await old.Agent.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK, "--dry-run hech narsani o'zgartirmaydi");
        (await phone.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await old.Admin.GetAsync(ApiV2.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DbAsync(db => db.AuditLog.CountAsync(a => a.Machine == AdminCli.Machine))).Should().Be(0);

        Server.Clock.Now = At(13, 10, 5);
        var real = await CliAsync("revoke-keys", "--installation", old.Id.ToString());
        real.Code.Should().Be(AdminCli.Ok);
        real.Output.Should().Contain($"Bekor qilindi — kompyuter kaliti 1, agent kaliti 2, telefon 1, sessiya {sessions}");
        real.Output.Should().NotContain("Sinov").And.NotContain(old.ApiKey, "ism va kalit chiqmaydi");
        (await old.Agent.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "bekor qilingan agent kaliti");
        (await second.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await old.Desktop.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await phone.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await old.Admin.GetAsync(ApiV2.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await DbAsync(db => db.Sessions.CountAsync(s => s.InstallationId == old.Id && s.RevokedAt == null))).Should().Be(0);
        (await DbAsync(db => db.Devices.SingleAsync(d => d.InstallationId == old.Id && d.Id == device))).IsActive.Should().BeTrue("terminal qatori qoladi");

        (await other.Agent.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK, "boshqa o'rnatmaga tegilmaydi");
        (await otherPhone.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await other.Admin.GetAsync(ApiV2.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);

        var audit = await DbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Machine == AdminCli.Machine).ToListAsync());
        audit.Should().OnlyContain(a => a.InstallationId == old.Id && a.Comment == "cli");
        var oldKeys = await DbAsync(db => db.ApiKeys.Where(k => k.InstallationId == old.Id).Select(k => k.Id).ToListAsync());
        oldKeys.Should().HaveCount(3).And.Contain(old.AgentKeyId);
        audit.Where(a => a.Entity == "ApiKey").Should().OnlyContain(a => a.Field == "Revoked");
        audit.Where(a => a.Entity == "ApiKey").Select(a => a.EntityId).Should().BeEquivalentTo(oldKeys);
        audit.Where(a => a.Entity != "ApiKey").Select(a => (a.Entity, a.Field, a.EntityId)).Should().Equal([("Device", "Deactivated", phoneId)]);

        (code, output) = await CliAsync("list");
        var oldBlock = output[output.IndexOf(old.Id.ToString(), StringComparison.Ordinal)..];
        oldBlock.Should().Contain("kalitlar: desktop 0, agent 0, bekor qilingan 3 · telefon 0 · agent oxirgi ko'rinish 2026-10-13 05:02:00 UTC");

        var again = await CliAsync("revoke-keys", "--installation", old.Id.ToString());
        again.Output.Should().Contain("kompyuter kaliti 0, agent kaliti 0, telefon 0, sessiya 0, ochiq kod 0", "takror — 0 ta");
        (await DbAsync(db => db.AuditLog.CountAsync(a => a.Machine == AdminCli.Machine))).Should().Be(4, "takror audit yozmaydi");

        (await CliAsync("revoke-keys", "--installation", Guid.NewGuid().ToString())).Code.Should().NotBe(AdminCli.Ok, "mavjud bo'lmagan o'rnatma");
        (await CliAsync("revoke-keys", "--dry-run")).Code.Should().NotBe(AdminCli.Ok);
    }
}

public sealed class CleanInstallTests : CleanInstallScenarios
{
    protected override TestServer CreateServer() => new();

    [Fact]
    public Task Same_terminal_serial_in_a_new_installation_leaves_the_old_one_untouched_() => Same_terminal_serial_in_a_new_installation_leaves_the_old_one_untouched();

    [Fact]
    public Task Revoke_keys_closes_one_installation_and_dry_run_changes_nothing_() => Revoke_keys_closes_one_installation_and_dry_run_changes_nothing();
}

/// <summary>Xuddi shu ssenariylar haqiqiy PostgreSQL'da — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class CleanInstallPostgresTests : CleanInstallScenarios
{
    private string? _database;

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer()
    {
        if (string.IsNullOrWhiteSpace(Admin))
            return null;
        _database = "oylik_test_" + Guid.NewGuid().ToString("N");
        return new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString);
    }

    protected override async Task CleanupAsync()
    {
        if (_database is null)
            return;
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    public Task Same_terminal_serial_in_a_new_installation_leaves_the_old_one_untouched_() => Same_terminal_serial_in_a_new_installation_leaves_the_old_one_untouched();

    [PostgresFact]
    public Task Revoke_keys_closes_one_installation_and_dry_run_changes_nothing_() => Revoke_keys_closes_one_installation_and_dry_run_changes_nothing();
}
