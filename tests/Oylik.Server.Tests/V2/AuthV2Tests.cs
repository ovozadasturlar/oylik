using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B1.2 (docs/api-v2.md §1–2): health protocol 2; yangi o'rnatmada admin (bir martalik parol) va boshlang'ich ma'lumot; kirish
/// (kalit + sessiya), rollar (403 NO_PERMISSION), telefon/agent v2 ga kirolmaydi, sessiya muddati/uzayishi/bekor qilinishi,
/// hisoblar (rowVersion 409, oxirgi admin himoyasi, parol almashtirish), audit.
/// </summary>
public sealed class AuthV2Tests : IDisposable
{
    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    private static async Task<ProblemDto> ProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        res.StatusCode.Should().Be(status);
        res.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!;
        problem.Code.Should().Be(code);
        problem.Status.Should().Be((int)status);
        return problem;
    }

    private async Task<HttpResponseMessage> LoginRawAsync(string apiKey, string login, string password)
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        return await client.PostAsJsonAsync(ApiV2.Routes.Login, new LoginRequest(login, password), Api.Json);
    }

    private static Task<List<UserDto>> UsersAsync(HttpClient client) => client.GetFromJsonAsync<List<UserDto>>(ApiV2.Routes.Users, Api.Json)!;

    private static async Task<UserDto> CreateUserAsync(HttpClient admin, string login, UserRole role, string password = "parol-123")
    {
        var res = await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest(login, login, role, password), Api.Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<UserDto>(Api.Json))!;
    }

    [Fact]
    public async Task Health_reports_protocol_2()
    {
        var health = await _server.CreateClient().GetFromJsonAsync<HealthResponse>(Api.Routes.Health, Api.Json);
        health!.Protocol.Should().Be(ApiV2.Protocol).And.Be(2);
    }

    [Fact]
    public async Task New_installation_gets_an_admin_with_a_one_time_password_and_seed_data()
    {
        var (_, id, apiKey, password) = await _server.RegisterV2Async("Korxona");
        password.Should().HaveLength(12);

        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var admin = await db.Users.SingleAsync(u => u.InstallationId == id);
            admin.Login.Should().Be("admin");
            admin.Role.Should().Be(UserRole.Admin);
            admin.PasswordHash.Should().StartWith("pbkdf2-sha256$").And.NotContain(password, "ochiq parol saqlanmaydi");
            (await db.Settings.SingleAsync(s => s.InstallationId == id)).CompanyName.Should().Be("Korxona");
            (await db.Branches.CountAsync(x => EF.Property<Guid>(x, ServerDb.InstallationColumn) == id)).Should().Be(2);
            (await db.Schedules.CountAsync(x => EF.Property<Guid>(x, ServerDb.InstallationColumn) == id)).Should().Be(3);
        }

        // O'sha InstallationId bilan qayta ro'yxat — 409 (B4 1g), admin yaratilmaydi, parol yo'q.
        var again = await _server.CreateClient().PostAsJsonAsync(Api.Routes.Installations, new RegisterInstallationRequest("Korxona", TestServer.RegistrationKey, id), Api.Json);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using (var scope = _server.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<ServerDb>().Users.CountAsync(u => u.InstallationId == id)).Should().Be(1);

        // Bir martalik parol ishlaydi
        var (client, login) = await _server.LoginV2Async(apiKey, "ADMIN", password); // login katta-kichik harf farqsiz
        login.User.Role.Should().Be(UserRole.Admin);
        login.ExpiresAt.Should().Be(_server.Clock.GetUtcNow() + ApiV2.SessionLifetime);
        (await UsersAsync(client)).Should().ContainSingle(u => u.Login == "admin");
    }

    [Fact]
    public async Task Login_failures_look_the_same_and_need_a_desktop_key()
    {
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        await ProblemAsync(await LoginRawAsync(apiKey, "admin", "noto'g'ri"), HttpStatusCode.Unauthorized, ProblemCodes.InvalidCredentials);
        await ProblemAsync(await LoginRawAsync(apiKey, "yo'q", password), HttpStatusCode.Unauthorized, ProblemCodes.InvalidCredentials);
        await ProblemAsync(await LoginRawAsync("boshqa-kalit", "admin", password), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);
        var noKey = await _server.CreateClient().PostAsJsonAsync(ApiV2.Routes.Login, new LoginRequest("admin", password), Api.Json);
        await ProblemAsync(noKey, HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);

        // Boshqa o'rnatma kaliti bilan — u o'rnatmada bunday hisob yo'q (paroli boshqa)
        var (_, _, otherKey, _) = await _server.RegisterV2Async("Boshqa");
        await ProblemAsync(await LoginRawAsync(otherKey, "admin", password), HttpStatusCode.Unauthorized, ProblemCodes.InvalidCredentials);
    }

    [Fact]
    public async Task V2_needs_key_and_session_phone_and_agent_are_refused()
    {
        var (desktop, id, apiKey, password) = await _server.RegisterV2Async();
        await ProblemAsync(await desktop.GetAsync(ApiV2.Routes.Users), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired); // kalit bor, sessiya yo'q

        var (session, _) = await _server.LoginV2Async(apiKey, "admin", password);
        var bearerOnly = _server.CreateClient();
        bearerOnly.DefaultRequestHeaders.Authorization = session.DefaultRequestHeaders.Authorization;
        await ProblemAsync(await bearerOnly.GetAsync(ApiV2.Routes.Users), HttpStatusCode.Forbidden, ProblemCodes.NoPermission); // kalitsiz

        // Telefon (qurilma tokeni) — v2 ga 403
        var (phone, _) = await _server.PairAsync(desktop, id);
        await ProblemAsync(await phone.GetAsync(ApiV2.Routes.Users), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await phone.PostAsJsonAsync(ApiV2.Routes.Logout, new { }, Api.Json), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        (await phone.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK, "v1 telefon yo'llari o'zgarmaydi");

        // Agent kaliti — v2 foydalanuvchi yo'llariga ham, kirishga ham 403
        var code = (await (await (await _server.AdminAsync(desktop)).PostAsJsonAsync(Api.Routes.JoinCodes(id), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json)).Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(id, code, "agent", ClientKind.Agent), Api.Json);
        var agentKey = (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
        await ProblemAsync(await LoginRawAsync(agentKey, "admin", password), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        var agent = _server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, agentKey);
        agent.DefaultRequestHeaders.Authorization = session.DefaultRequestHeaders.Authorization;
        await ProblemAsync(await agent.GetAsync(ApiV2.Routes.Users), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);

        // Sessiya boshqa o'rnatma kaliti bilan ishlamaydi
        var (_, _, otherKey, _) = await _server.RegisterV2Async("Boshqa");
        var mixed = _server.CreateClient();
        mixed.DefaultRequestHeaders.Add(Api.ApiKeyHeader, otherKey);
        mixed.DefaultRequestHeaders.Authorization = session.DefaultRequestHeaders.Authorization;
        await ProblemAsync(await mixed.GetAsync(ApiV2.Routes.Users), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);
    }

    [Theory]
    [InlineData(UserRole.Buxgalter)]
    [InlineData(UserRole.Rahbar)]
    [InlineData(UserRole.Qorovul)]
    public async Task Only_admin_manages_users_and_sessions(UserRole role)
    {
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        var user = await CreateUserAsync(admin, "sardor", role);
        user.Role.Should().Be(role);
        var (client, login) = await _server.LoginV2Async(apiKey, "sardor", "parol-123");
        login.User.Role.Should().Be(role);

        await ProblemAsync(await client.GetAsync(ApiV2.Routes.Users), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await client.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("x", "x", UserRole.Admin, "parol-123"), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        await ProblemAsync(await client.GetAsync(ApiV2.Routes.Sessions), HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        var adminId = (await UsersAsync(admin)).Single(u => u.Login == "admin").Id;
        await ProblemAsync(await client.PostAsJsonAsync(ApiV2.Routes.UserPassword(adminId), new SetPasswordRequest("yangi-parol"), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);

        // O'z parolini — joriy parol bilan
        await ProblemAsync(await client.PostAsJsonAsync(ApiV2.Routes.UserPassword(user.Id), new SetPasswordRequest("yangi-parol", "xato"), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.InvalidCredentials);
        (await client.PostAsJsonAsync(ApiV2.Routes.UserPassword(user.Id), new SetPasswordRequest("yangi-parol", "parol-123"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync(ApiV2.Routes.Logout, new { }, Api.Json)).StatusCode.Should().Be(HttpStatusCode.NoContent, "joriy sessiya qoladi");
        (await LoginRawAsync(apiKey, "sardor", "yangi-parol")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// B4 (1g): bootstrap faqat BIRINCHI admin'ni yaratadi (o'rnatmada hisob yo'q — B1 dan oldingi). Hisob bor bo'lsa — 403: ro'yxat
    /// kaliti mavjud admin'ni egallay olmaydi (parol, rol, sessiyalar o'zgarmaydi); tiklash — server operatori (AdminCliTests).
    /// </summary>
    [Fact]
    public async Task Bootstrap_only_creates_the_first_admin_and_never_takes_over_existing_accounts()
    {
        var (_, id, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        var anonymous = _server.CreateClient();

        await ProblemAsync(await anonymous.PostAsJsonAsync(ApiV2.Routes.AdminBootstrap, new BootstrapAdminRequest("xato", id), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.InvalidCredentials);
        await ProblemAsync(await anonymous.PostAsJsonAsync(ApiV2.Routes.AdminBootstrap, new BootstrapAdminRequest(TestServer.RegistrationKey, Guid.NewGuid()), Api.Json),
            HttpStatusCode.NotFound, ProblemCodes.NotFound);

        // Hisoblar bor — to'g'ri ro'yxat kaliti bilan ham rad; admin paroli va sessiyasi joyida
        await ProblemAsync(await anonymous.PostAsJsonAsync(ApiV2.Routes.AdminBootstrap, new BootstrapAdminRequest(TestServer.RegistrationKey, id), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);
        (await admin.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.OK, "sessiya yopilmadi");
        (await LoginRawAsync(apiKey, "admin", password)).StatusCode.Should().Be(HttpStatusCode.OK, "parol o'zgarmadi");

        // Admin yo'q, lekin boshqa hisob bor — baribir rad (uni ham egallab bo'lmaydi)
        var other = await CreateUserAsync(admin, "buxgalter", UserRole.Buxgalter);
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            db.Users.RemoveRange(db.Users.Where(u => u.InstallationId == id && u.Id != other.Id));
            await db.SaveChangesAsync();
        }
        await ProblemAsync(await anonymous.PostAsJsonAsync(ApiV2.Routes.AdminBootstrap, new BootstrapAdminRequest(TestServer.RegistrationKey, id), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);

        // Hisob umuman yo'q (B1 dan oldingi o'rnatma) — admin yaratiladi; keyingi urinish yana rad
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            db.Users.RemoveRange(db.Users.Where(u => u.InstallationId == id));
            await db.SaveChangesAsync();
        }
        var create = (await (await anonymous.PostAsJsonAsync(ApiV2.Routes.AdminBootstrap, new BootstrapAdminRequest(TestServer.RegistrationKey, id), Api.Json))
            .Content.ReadFromJsonAsync<BootstrapAdminResponse>(Api.Json))!;
        create.Should().Match<BootstrapAdminResponse>(b => b.Created && b.Login == "admin" && b.Password.Length == 12);
        (await _server.LoginV2Async(apiKey, "admin", create.Password)).Login.User.Role.Should().Be(UserRole.Admin);
        await ProblemAsync(await anonymous.PostAsJsonAsync(ApiV2.Routes.AdminBootstrap, new BootstrapAdminRequest(TestServer.RegistrationKey, id), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.NoPermission);

        using (var scope = _server.Services.CreateScope())
        {
            var audit = await scope.ServiceProvider.GetRequiredService<ServerDb>().AuditLog
                .Where(a => a.InstallationId == id && a.Comment != null && a.Comment.StartsWith("bootstrap")).OrderBy(a => a.Id).ToListAsync();
            audit.Select(a => a.Field).Should().Equal("Created");
        }
    }

    [Fact]
    public async Task User_edits_use_row_version_and_keep_the_last_admin()
    {
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        var (admin, login) = await _server.LoginV2Async(apiKey, "admin", password);
        var sardor = await CreateUserAsync(admin, "sardor", UserRole.Buxgalter);
        (await ProblemAsync(await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("SARDOR", "x", UserRole.Rahbar, "parol-123"), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.Validation)).Title.Should().Contain("band");
        await ProblemAsync(await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("a b", "x", UserRole.Rahbar, "parol-123"), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);
        await ProblemAsync(await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("nodir", "x", UserRole.Rahbar, "123"), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation);

        var renamed = await admin.PatchAsJsonAsync(ApiV2.Routes.User(sardor.Id), new UpdateUserRequest(Name: "Сардор", RowVersion: sardor.RowVersion), Api.Json);
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        var fresh = (await renamed.Content.ReadFromJsonAsync<UserDto>(Api.Json))!;
        fresh.Name.Should().Be("Сардор");
        fresh.RowVersion.Should().NotBe(sardor.RowVersion);

        // Eski rowVersion → 409 ROW_CONFLICT + joriy yozuv
        var stale = await admin.PatchAsJsonAsync(ApiV2.Routes.User(sardor.Id), new UpdateUserRequest(Role: UserRole.Rahbar, RowVersion: sardor.RowVersion), Api.Json);
        var problem = await ProblemAsync(stale, HttpStatusCode.Conflict, ProblemCodes.RowConflict);
        problem.Current!.Value.Deserialize<UserDto>(Api.Json)!.Name.Should().Be("Сардор");
        (await UsersAsync(admin)).Single(u => u.Id == sardor.Id).Role.Should().Be(UserRole.Buxgalter, "eski versiya ustiga yozilmadi");

        // Oxirgi faol Admin: rolini tushirib/o'chirib bo'lmaydi
        var me = login.User;
        await ProblemAsync(await admin.PatchAsJsonAsync(ApiV2.Routes.User(me.Id), new UpdateUserRequest(IsActive: false, RowVersion: me.RowVersion), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.Validation);
        await ProblemAsync(await admin.PatchAsJsonAsync(ApiV2.Routes.User(me.Id), new UpdateUserRequest(Role: UserRole.Rahbar, RowVersion: me.RowVersion), Api.Json),
            HttpStatusCode.Conflict, ProblemCodes.Validation);
        // Ikkinchi admin bo'lsa — mumkin
        var promoted = await admin.PatchAsJsonAsync(ApiV2.Routes.User(sardor.Id), new UpdateUserRequest(Role: UserRole.Admin, RowVersion: fresh.RowVersion), Api.Json);
        promoted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PatchAsJsonAsync(ApiV2.Routes.User(me.Id), new UpdateUserRequest(Role: UserRole.Rahbar, RowVersion: me.RowVersion), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await ProblemAsync(await admin.GetAsync(ApiV2.Routes.Users), HttpStatusCode.Forbidden, ProblemCodes.NoPermission); // rol darhol amal qiladi

        using var scope = _server.Services.CreateScope();
        var audit = await scope.ServiceProvider.GetRequiredService<ServerDb>().AuditLog.Where(a => a.Entity == "User").OrderBy(a => a.Id).ToListAsync();
        audit.Select(a => a.Field).Should().Equal("Created", "Name", "Role", "Role");
        audit.Should().AllSatisfy(a => { a.UserLogin.Should().Be("admin"); a.Machine.Should().Be("Korxona"); });
        audit[1].Should().Match<AuditRecord>(a => a.OldValue == "sardor" && a.NewValue == "Сардор");
    }

    [Fact]
    public async Task Sessions_expire_slide_and_can_be_revoked()
    {
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        var sardor = await CreateUserAsync(admin, "sardor", UserRole.Buxgalter);
        var (s1, _) = await _server.LoginV2Async(apiKey, "sardor", "parol-123");
        var (s2, _) = await _server.LoginV2Async(apiKey, "sardor", "parol-123");

        // Ishlatilgan sessiya uzayadi: 11 soatdan keyin ham, yana 11 soatdan keyin ham ishlaydi; ishlatilmagani 12 soatda tugaydi.
        _server.Clock.Advance(TimeSpan.FromHours(11));
        (await admin.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await s1.PostAsJsonAsync(ApiV2.Routes.UserPassword(sardor.Id), new SetPasswordRequest("parol-123", "parol-123"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent); // s1 ishlatildi; s2 (boshqa sessiya) yopildi
        await ProblemAsync(await s2.PostAsJsonAsync(ApiV2.Routes.Logout, new { }, Api.Json), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);
        _server.Clock.Advance(TimeSpan.FromHours(11));
        (await admin.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.OK, "uzaygan");
        (await s1.PostAsJsonAsync(ApiV2.Routes.UserPassword(sardor.Id), new SetPasswordRequest("parol-123", "parol-123"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent, "s1 ham uzaygan (11 soatda ishlatilgan)");
        _server.Clock.Advance(TimeSpan.FromHours(2));
        (await admin.GetAsync(ApiV2.Routes.Sessions)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Admin sessiyalarni ko'radi va bekor qiladi
        var sessions = (await admin.GetFromJsonAsync<List<SessionDto>>(ApiV2.Routes.Sessions, Api.Json))!;
        sessions.Select(s => s.UserLogin).Should().BeEquivalentTo(["admin", "sardor"]);
        var target = sessions.Single(s => s.UserLogin == "sardor");
        target.DeviceName.Should().Be("Test-PC");
        (await admin.DeleteAsync(ApiV2.Routes.Session(target.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ProblemAsync(await s1.PostAsJsonAsync(ApiV2.Routes.Logout, new { }, Api.Json), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);

        // Ishlatilmagan sessiya 12 soatda tugaydi
        var (s3, _) = await _server.LoginV2Async(apiKey, "sardor", "parol-123");
        _server.Clock.Advance(ApiV2.SessionLifetime + TimeSpan.FromSeconds(1));
        await ProblemAsync(await s3.PostAsJsonAsync(ApiV2.Routes.Logout, new { }, Api.Json), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);

        // Hisob o'chirilsa — sessiyalari yopiladi, kirish ham yo'q
        (await admin.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "admin ham ishlatilmadi — 12 soat o'tdi");
        var (admin2, _) = await _server.LoginV2Async(apiKey, "admin", password);
        var (s4, _) = await _server.LoginV2Async(apiKey, "sardor", "parol-123");
        var current = (await UsersAsync(admin2)).Single(u => u.Id == sardor.Id);
        (await admin2.PatchAsJsonAsync(ApiV2.Routes.User(sardor.Id), new UpdateUserRequest(IsActive: false, RowVersion: current.RowVersion), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await ProblemAsync(await s4.PostAsJsonAsync(ApiV2.Routes.Logout, new { }, Api.Json), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);
        await ProblemAsync(await LoginRawAsync(apiKey, "sardor", "parol-123"), HttpStatusCode.Unauthorized, ProblemCodes.InvalidCredentials);
    }
}

/// <summary>
/// B4 (1a): eski desktop sinxroni SUKUT bo'yicha yopiq (Oylik:LegacyDesktopSync berilmagan) — desktop kaliti sessiyasiz xodim/voqea
/// yozolmaydi (426), telefon va agent ishlayveradi.
/// </summary>
public sealed class LegacyDesktopSyncTests : IDisposable
{
    private readonly TestServer _server = new(legacyDesktopSync: null);

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task Old_desktop_sync_gets_426_phone_keeps_working()
    {
        var (desktop, id, _, _) = await _server.RegisterV2Async();
        var (phone, _) = await _server.PairAsync(desktop, id);
        foreach (var res in new[]
                 {
                     await desktop.GetAsync(Api.Routes.Employees),
                     await desktop.PutAsJsonAsync(Api.Routes.Employees, Array.Empty<EmployeeDto>(), Api.Json),
                     await desktop.GetAsync($"{Api.Routes.Events}?sinceSeq=0"),
                     await desktop.PutAsJsonAsync(Api.Routes.Employees,
                         new[] { new EmployeeDto(Guid.NewGuid(), "Sinov Xodim", null, false, _server.Clock.GetUtcNow(), TabelNo: "7") }, Api.Json),
                     await desktop.PostAsJsonAsync(Api.Routes.Events,
                         new[] { new AttendanceEventDto(Guid.NewGuid(), Guid.NewGuid(), AttendanceType.In, _server.Clock.GetUtcNow().AddDays(-3), null) }, Api.Json),
                     await desktop.PostAsJsonAsync($"/api/attendance/events/{Guid.NewGuid()}/void", new VoidEventRequest("xato"), Api.Json),
                 })
        {
            res.StatusCode.Should().Be(HttpStatusCode.UpgradeRequired);
            (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(ProblemCodes.ProtocolMismatch);
        }
        (await phone.GetAsync(Api.Routes.Employees)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await phone.GetAsync($"{Api.Routes.Events}?sinceSeq=0")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
