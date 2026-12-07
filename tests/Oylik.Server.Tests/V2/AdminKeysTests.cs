using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (4b-A): mashina kalitini bekor qilish — GET /api/v2/admin/keys, POST …/{id}/revoke. Bekor qilingan kalit hamma joyda 401
/// (v1 AuthFilter, v2 sessiya, login, hub), sessiyalari yopiladi, ochiq hub ulanishi uziladi, agent terminal egasi bo'lmay qoladi.
/// </summary>
public abstract class AdminKeysScenarios : IAsyncLifetime
{
    protected TestServer Server = null!;
    private readonly List<HubConnection> _hubs = [];
    private Guid _installation;
    private string _mainKey = "";
    private string _password = "";
    private HttpClient _admin = null!;

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        if (CreateServer() is not { } server)
            return;
        Server = server;
        var (desktop, id, key, password) = await Server.RegisterV2Async("Sinov korxona");
        _installation = id;
        _mainKey = key;
        _password = password;
        _admin = await Server.AdminAsync(desktop);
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

    /// <summary>JOIN orqali ikkinchi mashina kaliti (desktop yoki agent).</summary>
    private async Task<(string Key, Guid Id)> JoinAsync(ClientKind kind, string name)
    {
        var res = await _admin.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(kind), Api.Json);
        res.EnsureSuccessStatusCode();
        var code = (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = await Server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(_installation, code, name, kind), Api.Json);
        join.EnsureSuccessStatusCode();
        var key = (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
        var keys = await ListAsync();
        return (key, keys.Single(k => k.Name == name).Id);
    }

    private HttpClient KeyClient(string key)
    {
        var client = Server.CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, key);
        return client;
    }

    private async Task<List<ApiKeyDto>> ListAsync(HttpClient? admin = null) =>
        (await (admin ?? _admin).GetFromJsonAsync<List<ApiKeyDto>>(ApiV2.Routes.AdminKeys, Api.Json))!;

    private Task<HttpResponseMessage> RevokeAsync(Guid id, HttpClient? admin = null) =>
        (admin ?? _admin).PostAsync(ApiV2.Routes.RevokeKey(id), null);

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

    private async Task<List<AuditRecord>> AuditAsync(string entity)
    {
        using var scope = Server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ServerDb>().AuditLog.AsNoTracking()
            .Where(a => a.InstallationId == _installation && a.Entity == entity).ToListAsync();
    }

    protected async Task List_shows_desktop_and_agent_keys_with_current_flag_and_last_seen()
    {
        var (agentKey, agentId) = await JoinAsync(ClientKind.Agent, "Agent-PC");
        (await ListAsync()).Single(k => k.Id == agentId).LastSeenAt.Should().BeNull("hali so'rov kelmagan");

        (await KeyClient(agentKey).GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);
        var seen = Server.Clock.GetUtcNow();

        var raw = await _admin.GetStringAsync(ApiV2.Routes.AdminKeys);
        raw.Should().NotContain(agentKey).And.NotContain(_mainKey, "kalitning o'zi hech qachon qaytarilmaydi");
        var keys = await ListAsync();
        keys.Should().HaveCount(2);
        keys.Single(k => k.IsCurrent).Kind.Should().Be(ClientKind.Desktop);
        var agent = keys.Single(k => k.Id == agentId);
        agent.Should().Match<ApiKeyDto>(k => k.Kind == ClientKind.Agent && !k.IsRevoked && !k.IsCurrent && k.Name == "Agent-PC");
        agent.LastSeenAt.Should().Be(seen);

        // LastSeenAt daqiqada bir marta: 30 s ichidagi so'rov yozmaydi, 1 daqiqadan keyingisi yozadi
        Server.Clock.Advance(TimeSpan.FromSeconds(30));
        await KeyClient(agentKey).GetAsync(Api.Routes.Employees);
        (await ListAsync()).Single(k => k.Id == agentId).LastSeenAt.Should().Be(seen);
        Server.Clock.Advance(TimeSpan.FromSeconds(31));
        await KeyClient(agentKey).GetAsync(Api.Routes.Employees);
        (await ListAsync()).Single(k => k.Id == agentId).LastSeenAt.Should().Be(Server.Clock.GetUtcNow());
    }

    protected async Task Revoked_key_gets_401_everywhere_sessions_closed_and_audited()
    {
        var (otherKey, otherId) = await JoinAsync(ClientKind.Desktop, "Buxgalteriya-PC");
        var (otherSession, _) = await Server.LoginV2Async(otherKey, "admin", _password);
        (await otherSession.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await RevokeAsync(otherId);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        (await res.Content.ReadFromJsonAsync<ApiKeyDto>(Api.Json))!.IsRevoked.Should().BeTrue();

        (await otherSession.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "v2 sessiya (kalit bekor)");
        (await KeyClient(otherKey).GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "v1 AuthFilter");
        var login = await KeyClient(otherKey).PostAsJsonAsync(ApiV2.Routes.Login, new LoginRequest("admin", _password, "PC"), Api.Json);
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "bekor qilingan kalit bilan kirib bo'lmaydi");
        var hub = () => HubAsync(otherKey);
        await hub.Should().ThrowAsync<HttpRequestException>("hub negotiate — 401");

        (await _admin.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.OK, "joriy kalit ishlayveradi");
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            (await db.Sessions.AsNoTracking().Where(s => s.ApiKeyId == otherId).ToListAsync())
                .Should().NotBeEmpty().And.OnlyContain(s => s.RevokedAt != null, "o'sha kalit sessiyalari yopildi");
            (await db.Sessions.AsNoTracking().Where(s => s.ApiKeyId != otherId && s.InstallationId == _installation).ToListAsync())
                .Should().Contain(s => s.RevokedAt == null, "boshqa kalit sessiyalari tegilmaydi");
        }
        var audit = (await AuditAsync("ApiKey")).Should().ContainSingle().Subject;
        audit.Should().Match<AuditRecord>(a => a.EntityId == otherId && a.Field == "Revoked" && a.UserLogin == "admin");

        // Takror — idempotent (200, audit ko'paymaydi)
        (await RevokeAsync(otherId)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AuditAsync("ApiKey")).Should().ContainSingle();
        (await ListAsync()).Single(k => k.Id == otherId).IsRevoked.Should().BeTrue();
    }

    protected async Task Current_key_other_installation_and_non_admin_are_refused()
    {
        var current = (await ListAsync()).Single(k => k.IsCurrent);
        var res = await RevokeAsync(current.Id);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, "Admin o'zini qulflab qo'ymasin");
        (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(ProblemCodes.Validation);

        var (otherDesktop, _, _, _) = await Server.RegisterV2Async("Boshqa korxona");
        var otherAdmin = await Server.AdminAsync(otherDesktop);
        var foreign = (await ListAsync(otherAdmin)).Single();
        (await RevokeAsync(foreign.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound, "boshqa o'rnatma kaliti");
        (await ListAsync()).Should().NotContain(k => k.Id == foreign.Id);

        var create = await _admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("bux", "Buxgalter", UserRole.Buxgalter, "parol-1234"), Api.Json);
        create.EnsureSuccessStatusCode();
        var (bux, _) = await Server.LoginV2Async(_mainKey, "bux", "parol-1234");
        (await bux.GetAsync(ApiV2.Routes.AdminKeys)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RevokeAsync(foreign.Id, bux)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    protected async Task Revoking_aborts_open_hub_connection_of_that_key_only()
    {
        var (otherKey, otherId) = await JoinAsync(ClientKind.Desktop, "Kassa-PC");
        var other = await HubAsync(otherKey);
        var main = await HubAsync(_mainKey);
        var closed = new TaskCompletionSource();
        other.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };

        (await RevokeAsync(otherId)).StatusCode.Should().Be(HttpStatusCode.OK);

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        other.State.Should().Be(HubConnectionState.Disconnected);
        main.State.Should().Be(HubConnectionState.Connected, "joriy kalit ulanishi tegilmaydi");
    }

    protected async Task Revoked_agent_no_longer_owns_terminals_new_agent_takes_them()
    {
        var (agent1, agent1Id) = await JoinAsync(ClientKind.Agent, "Agent-1");
        var (agent2, _) = await JoinAsync(ClientKind.Agent, "Agent-2");
        var terminals = new[] { new TerminalConfigDto("SN-0001", "Kirish", TerminalMode.Auto, true) };
        (await KeyClient(agent1).PutAsJsonAsync(ApiV2.Routes.Terminals, terminals, Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        var taken = await KeyClient(agent2).PutAsJsonAsync(ApiV2.Routes.Terminals, terminals, Api.Json);
        taken.StatusCode.Should().Be(HttpStatusCode.Conflict, "terminal tirik agentniki");

        (await RevokeAsync(agent1Id)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await KeyClient(agent1).PutAsJsonAsync(ApiV2.Routes.Terminals, terminals, Api.Json)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await KeyClient(agent2).PutAsJsonAsync(ApiV2.Routes.Terminals, terminals, Api.Json)).StatusCode
            .Should().Be(HttpStatusCode.OK, "bekor qilingan agent egasi hisoblanmaydi");
    }

    protected async Task Cli_list_counts_only_active_keys_and_shows_revoked()
    {
        var (_, agentId) = await JoinAsync(ClientKind.Agent, "Agent-PC");
        (await RevokeAsync(agentId)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = Server.Services.CreateScope();
        var output = new StringWriter();
        (await AdminCli.RunAsync(["admin", "list"], scope.ServiceProvider.GetRequiredService<ServerDb>(), Server.Clock, output)).Should().Be(AdminCli.Ok);
        output.ToString().Should().Contain("kalitlar: desktop 1, agent 0, bekor qilingan 1");
    }
}

public sealed class AdminKeysTests : AdminKeysScenarios
{
    protected override TestServer CreateServer() => new();

    [Fact] public Task List_shows_desktop_and_agent_keys_with_current_flag_and_last_seen_() => List_shows_desktop_and_agent_keys_with_current_flag_and_last_seen();
    [Fact] public Task Revoked_key_gets_401_everywhere_sessions_closed_and_audited_() => Revoked_key_gets_401_everywhere_sessions_closed_and_audited();
    [Fact] public Task Current_key_other_installation_and_non_admin_are_refused_() => Current_key_other_installation_and_non_admin_are_refused();
    [Fact] public Task Revoking_aborts_open_hub_connection_of_that_key_only_() => Revoking_aborts_open_hub_connection_of_that_key_only();
    [Fact] public Task Revoked_agent_no_longer_owns_terminals_new_agent_takes_them_() => Revoked_agent_no_longer_owns_terminals_new_agent_takes_them();
    [Fact] public Task Cli_list_counts_only_active_keys_and_shows_revoked_() => Cli_list_counts_only_active_keys_and_shows_revoked();
}

/// <summary>Xuddi shu ssenariylar PostgreSQL'da (ExecuteUpdate + timestamptz/UtcTicks konversiyasi) — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class AdminKeysPostgresTests : AdminKeysScenarios
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer() => string.IsNullOrWhiteSpace(Admin)
        ? null
        : new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString);

    protected override async Task CleanupAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact] public Task List_shows_desktop_and_agent_keys_with_current_flag_and_last_seen_() => List_shows_desktop_and_agent_keys_with_current_flag_and_last_seen();
    [PostgresFact] public Task Revoked_key_gets_401_everywhere_sessions_closed_and_audited_() => Revoked_key_gets_401_everywhere_sessions_closed_and_audited();
    [PostgresFact] public Task Current_key_other_installation_and_non_admin_are_refused_() => Current_key_other_installation_and_non_admin_are_refused();
    [PostgresFact] public Task Revoking_aborts_open_hub_connection_of_that_key_only_() => Revoking_aborts_open_hub_connection_of_that_key_only();
    [PostgresFact] public Task Revoked_agent_no_longer_owns_terminals_new_agent_takes_them_() => Revoked_agent_no_longer_owns_terminals_new_agent_takes_them();
    [PostgresFact] public Task Cli_list_counts_only_active_keys_and_shows_revoked_() => Cli_list_counts_only_active_keys_and_shows_revoked();
}
