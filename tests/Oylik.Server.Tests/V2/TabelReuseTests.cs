using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Data.Sync;
using Oylik.Server.V2;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// H1: o'chirilgan/nofaol xodim tabeli va terminal tanishi. Snapshot (agent ko'radigan v1 nusxa) tabelni SAQLAYDI — agent nofaol xodimni shu
/// raqam bilan terminaldan o'chiradi; tanish faqat FAOL va Staff'da bor xodimga tushadi; o'chirilgan va nofaol xodim tabeli qayta berilmaydi
/// (avtomatik, qo'lda, Excel importida); bir tabelda bir nechta faol — Unknown (jim tanlanmaydi). Staff umuman yo'q o'rnatma (0.2.0 dan
/// yangilangan) — avvalgidek faol snapshot'lar. SQLite va PostgreSQL.
/// </summary>
public abstract class TabelReuseScenarios : IAsyncLifetime
{
    private TestServer? _server;
    private HttpClient _bux = null!;
    private HttpClient _agent = null!;
    private Guid _installation;
    private static long _serialNo = 5000;

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    private TestServer Server => _server!;

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    public async Task InitializeAsync()
    {
        _server = CreateServer();
        if (_server is null)
            return;
        _server.Clock.Now = At(13, 10);
        (_, _installation, var apiKey, var password) = await _server.RegisterV2Async();
        (_bux, _) = await _server.LoginV2Async(apiKey, "admin", password);
        _agent = await TerminalAgentAsync(apiKey, _installation, "SN-H1");
    }

    public async Task DisposeAsync()
    {
        _server?.Dispose();
        await CleanupAsync();
    }

    private async Task<HttpClient> TerminalAgentAsync(string apiKey, Guid installation, string serial)
    {
        var desktop = new ServerClient("http://localhost", apiKey, await Server.AdminHttpAsync(apiKey));
        var code = (await desktop.CreateJoinCodeAsync(installation, ClientKind.Agent)).Code;
        var joined = await new ServerClient("http://localhost", null, Server.CreateClient()).JoinAsync(installation, code, "Agent", ClientKind.Agent);
        var agent = Server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, joined.ApiKey);
        (await agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto> { new(serial, "Kirish", TerminalMode.Auto, true) }, Api.Json))
            .EnsureSuccessStatusCode();
        (await agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus, new List<TerminalStatusV2Dto> { new(serial, true, At(12, 7), null, 1, 1, 0, Guid.NewGuid()) },
            Api.Json)).EnsureSuccessStatusCode();
        return agent;
    }

    private async Task<T> DbAsync<T>(Func<ServerDb, Task<T>> query)
    {
        using var scope = Server.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ServerDb>());
    }

    private async Task<EmployeeV2Dto> CreateAsync(string name, string? tabel = null)
    {
        var res = await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name, TabelNo: tabel), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<EmployeeV2Dto>(Api.Json))!;
    }

    private static TapDto Tap(string tabel, DateTimeOffset at, string serial = "SN-H1") => new(serial, Interlocked.Increment(ref _serialNo), at, tabel, null);

    private async Task<PostTapsResponse> TapsAsync(HttpClient agent, params TapDto[] taps)
    {
        var res = await agent.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, taps.ToList(), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<PostTapsResponse>(Api.Json))!;
    }

    private Task<List<Guid>> EventOwnersAsync(Guid installation) =>
        DbAsync(db => db.Events.Where(e => e.InstallationId == installation && !e.IsVoided).Select(e => e.EmployeeId).ToListAsync());

    private static async Task ConflictAsync(HttpResponseMessage res) =>
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());

    protected async Task Deleted_employee_keeps_its_tabel_for_the_agent_reserved_and_gets_no_taps()
    {
        if (_server is null)
            return;
        var first = await CreateAsync("Sinov Birinchi");
        var gone = await CreateAsync("Sinov O'chiriladi");
        (await _bux.DeleteAsync(ApiV2.Routes.Employee(gone.Id))).EnsureSuccessStatusCode();
        var fresh = await CreateAsync("Sinov Yangi");
        int.Parse(fresh.TabelNo!).Should().Be(int.Parse(gone.TabelNo!) + 1, "o'chirilgan xodimning tabeli qayta berilmaydi");
        await ConflictAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov Band", TabelNo: gone.TabelNo), Api.Json));
        await ConflictAsync(await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(fresh.Id),
            new UpdateEmployeeRequest(TabelNo: gone.TabelNo, RowVersion: fresh.RowVersion), Api.Json));

        var agentView = (await _agent.GetFromJsonAsync<List<EmployeeDto>>(Api.Routes.Employees, Api.Json))!;
        agentView.Should().ContainSingle(e => e.Id == gone.Id).Which.Should().Match<EmployeeDto>(e => !e.IsActive && e.TabelNo == gone.TabelNo,
            "agent uni terminaldan o'chirishi uchun — nofaol, tabeli bilan");
        agentView.Where(e => e.TabelNo == gone.TabelNo).Should().ContainSingle("tabel boshqa xodimda takrorlanmaydi");

        var r = await TapsAsync(_agent, Tap(gone.TabelNo!, At(12, 8)), Tap(fresh.TabelNo!, At(12, 8)), Tap(first.TabelNo!, At(12, 8)));
        (r.Accepted.Count, r.Unknown.Count).Should().Be((2, 1));
        (await EventOwnersAsync(_installation)).Should().BeEquivalentTo([fresh.Id, first.Id], "o'chirilgan xodimga tanish tushmaydi");
    }

    protected async Task Inactive_employee_tabel_is_taken_and_gets_no_taps()
    {
        if (_server is null)
            return;
        var resting = await CreateAsync("Sinov Nofaol");
        (await _bux.PatchAsJsonAsync(ApiV2.Routes.Employee(resting.Id), new UpdateEmployeeRequest(IsActive: false, RowVersion: resting.RowVersion), Api.Json))
            .EnsureSuccessStatusCode();
        var next = await CreateAsync("Sinov Keyingi");
        int.Parse(next.TabelNo!).Should().Be(int.Parse(resting.TabelNo!) + 1, "nofaol xodim tabeli avtomatik berilmaydi");
        await ConflictAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov Band", TabelNo: resting.TabelNo), Api.Json));

        (await TapsAsync(_agent, Tap(resting.TabelNo!, At(12, 9)))).Unknown.Should().ContainSingle("nofaol xodimga tanish tushmaydi");
        (await EventOwnersAsync(_installation)).Should().BeEmpty();
    }

    /// <summary>
    /// Zanjir: terminaldan import (agent PutEmployees — snapshot + Staff) → tabel 1 o'chirildi → yangi xodim → tabel 1 ga tanish: tanish
    /// o'chirilganga tushmaydi; 1 band qoladi (yangi xodim keyingi raqamni oladi, qo'lda 1 — 409, agent ham 1 bilan yangi xodim yaratmaydi).
    /// </summary>
    protected async Task Terminal_import_then_delete_keeps_tabel_one_reserved()
    {
        if (_server is null)
            return;
        var (one, two) = (TestServer.Employee("Sinov Terminal Bir") with { TabelNo = "1" }, TestServer.Employee("Sinov Terminal Ikki") with { TabelNo = "2" });
        await TestServer.PutEmployeesAsync(_agent, one, two);
        var staff = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!;
        staff.Select(e => (e.Id, e.TabelNo)).Should().BeEquivalentTo([(one.Id, "1"), (two.Id, "2")]);

        (await _bux.DeleteAsync(ApiV2.Routes.Employee(one.Id))).EnsureSuccessStatusCode();
        var fresh = await CreateAsync("Sinov Yangi");
        fresh.TabelNo.Should().Be("3", "o'chirilgan xodimning 1 tabeli band qoladi");
        await ConflictAsync(await _bux.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov Band", TabelNo: "1"), Api.Json));
        var put = await _agent.PutAsJsonAsync(Api.Routes.Employees, new[] { TestServer.Employee("Sinov Terminal Uch") with { TabelNo = "1" } }, Api.Json);
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        (await put.Content.ReadAsStringAsync()).Should().Contain("\"skipped\":1", "agent ham band tabel bilan xodim yaratmaydi");

        var r = await TapsAsync(_agent, Tap("1", At(12, 8)), Tap("2", At(12, 8)), Tap("3", At(12, 8)));
        (r.Accepted.Count, r.Unknown.Count).Should().Be((2, 1));
        (await EventOwnersAsync(_installation)).Should().BeEquivalentTo([two.Id, fresh.Id], "o'chirilgan xodimga tanish tushmaydi");
    }

    /// <summary>Excel oy importi: fayldagi tabel o'chirilgan xodimniki — yangi xodim boshqa (keyingi) raqam oladi.</summary>
    protected async Task Excel_import_does_not_reuse_a_deleted_tabel()
    {
        if (_server is null)
            return;
        var gone = await CreateAsync("Sinov O'chiriladi");
        (await _bux.DeleteAsync(ApiV2.Routes.Employee(gone.Id))).EnsureSuccessStatusCode();
        var res = await _bux.PostAsJsonAsync(ApiV2.Routes.Import,
            new ImportRequest(2026, 10, [new ImportRowDto("Sinov Fayldan", 3_000_000, 100_000, 0, TabelNo: gone.TabelNo)], EmployeesOnly: true), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var staff = (await _bux.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!;
        staff.Should().ContainSingle(e => e.FullName == "Sinov Fayldan").Which.TabelNo.Should().Be((int.Parse(gone.TabelNo!) + 1).ToString());
    }

    /// <summary>
    /// Bir tabel bir nechta faol xodimda (eski ma'lumot) — jim tanlanmaydi, Unknown; Staff'da yo'q faol snapshot (eski v1 xodimi) tanish
    /// olmaydi va tabeli band emas — yangi xodim shu raqamni olsa, tanish faqat unga tushadi.
    /// </summary>
    protected async Task Ambiguous_or_staffless_tabel_is_never_guessed()
    {
        if (_server is null)
            return;
        var a = await CreateAsync("Sinov A");
        var b = await CreateAsync("Sinov B");
        var c = await CreateAsync("Sinov C");
        var legacy = Guid.NewGuid();
        await DbAsync(db => db.Employees.Where(e => e.InstallationId == _installation && e.EmployeeId == b.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.TabelNo, a.TabelNo)));
        await DbAsync(async db =>
        {
            db.Employees.Add(new EmployeeSnapshot
            {
                InstallationId = _installation, EmployeeId = legacy, FullName = "Sinov Eski", IsActive = true, TabelNo = "900", UpdatedAt = At(1, 8),
            });
            return await db.SaveChangesAsync();
        });

        var r = await TapsAsync(_agent, Tap(a.TabelNo!, At(12, 8)), Tap("900", At(12, 8)), Tap(c.TabelNo!, At(12, 8)));
        (r.Accepted.Count, r.Unknown.Count).Should().Be((1, 2));
        (await EventOwnersAsync(_installation)).Should().Equal(c.Id);

        var claimed = await CreateAsync("Sinov Yangi", "900");
        (await TapsAsync(_agent, Tap("900", At(12, 9)))).Accepted.Should().ContainSingle();
        (await EventOwnersAsync(_installation)).Should().BeEquivalentTo([c.Id, claimed.Id]);
    }

    /// <summary>Staff umuman yo'q o'rnatma (0.2.0 dan yangilangan, v2 xodimi hali yo'q) — faol snapshot tanish oladi, nofaoli olmaydi.</summary>
    protected async Task Installation_without_staff_still_resolves_active_snapshots()
    {
        if (_server is null)
            return;
        var (_, id, apiKey, _) = await Server.RegisterV2Async();
        var agent = await TerminalAgentAsync(apiKey, id, "SN-OLD");
        var (active, resting) = (Guid.NewGuid(), Guid.NewGuid());
        await DbAsync(async db =>
        {
            db.Employees.Add(new EmployeeSnapshot { InstallationId = id, EmployeeId = active, FullName = "Sinov Faol", IsActive = true, TabelNo = "3", UpdatedAt = At(1, 8) });
            db.Employees.Add(new EmployeeSnapshot { InstallationId = id, EmployeeId = resting, FullName = "Sinov Nofaol", IsActive = false, TabelNo = "4", UpdatedAt = At(1, 8) });
            return await db.SaveChangesAsync();
        });
        (await DbAsync(db => db.Staff.CountAsync(e => EF.Property<Guid>(e, ServerDb.InstallationColumn) == id))).Should().Be(0);

        var r = await TapsAsync(agent, Tap("3", At(12, 8), "SN-OLD"), Tap("4", At(12, 8), "SN-OLD"));
        (r.Accepted.Count, r.Unknown.Count).Should().Be((1, 1));
        (await EventOwnersAsync(id)).Should().Equal(active);
    }
}

public sealed class TabelReuseTests : TabelReuseScenarios
{
    protected override TestServer CreateServer() => new();

    [Fact]
    public Task Deleted_employee_keeps_its_tabel_for_the_agent_reserved_and_gets_no_taps_() => Deleted_employee_keeps_its_tabel_for_the_agent_reserved_and_gets_no_taps();

    [Fact]
    public Task Inactive_employee_tabel_is_taken_and_gets_no_taps_() => Inactive_employee_tabel_is_taken_and_gets_no_taps();

    [Fact]
    public Task Excel_import_does_not_reuse_a_deleted_tabel_() => Excel_import_does_not_reuse_a_deleted_tabel();

    [Fact]
    public Task Terminal_import_then_delete_keeps_tabel_one_reserved_() => Terminal_import_then_delete_keeps_tabel_one_reserved();

    [Fact]
    public Task Ambiguous_or_staffless_tabel_is_never_guessed_() => Ambiguous_or_staffless_tabel_is_never_guessed();

    [Fact]
    public Task Installation_without_staff_still_resolves_active_snapshots_() => Installation_without_staff_still_resolves_active_snapshots();
}

/// <summary>Xuddi shu ssenariylar haqiqiy PostgreSQL'da — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class TabelReusePostgresTests : TabelReuseScenarios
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
    public Task Deleted_employee_keeps_its_tabel_for_the_agent_reserved_and_gets_no_taps_() => Deleted_employee_keeps_its_tabel_for_the_agent_reserved_and_gets_no_taps();

    [PostgresFact]
    public Task Inactive_employee_tabel_is_taken_and_gets_no_taps_() => Inactive_employee_tabel_is_taken_and_gets_no_taps();

    [PostgresFact]
    public Task Excel_import_does_not_reuse_a_deleted_tabel_() => Excel_import_does_not_reuse_a_deleted_tabel();

    [PostgresFact]
    public Task Terminal_import_then_delete_keeps_tabel_one_reserved_() => Terminal_import_then_delete_keeps_tabel_one_reserved();

    [PostgresFact]
    public Task Ambiguous_or_staffless_tabel_is_never_guessed_() => Ambiguous_or_staffless_tabel_is_never_guessed();

    [PostgresFact]
    public Task Installation_without_staff_still_resolves_active_snapshots_() => Installation_without_staff_still_resolves_active_snapshots();
}
