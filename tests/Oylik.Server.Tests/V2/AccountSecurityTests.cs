using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Server.V2;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (1i): parol va sessiya — yangi parol ≥ 8 belgi (eski qisqa parol bilan kirish ishlaydi), hisob qulfi (5 xato → 15 daqiqa,
/// 429 ACCOUNT_LOCKED, Detail — daqiqa), PBKDF2 600k va eski xeshni kirishda qayta xeshlash, o'z parolini faqat joriy parol bilan
/// (Admin ham), sessiyaning 7 kunlik mutlaq chegarasi, sessiya — ochilgan kompyuter kalitiga bog'liq.
/// </summary>
public abstract class AccountSecurityScenarios : IAsyncLifetime
{
    protected TestServer Server = null!;

    /// <summary>Login limiti (IP, real vaqt) bu testlarda halal bermasin — qulf FakeClock bilan tekshiriladi.</summary>
    protected static readonly Dictionary<string, string> Settings = new() { ["Oylik:LoginPermitsPerMinute"] = "10000" };

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    private string _apiKey = "";
    private Guid _installation;
    private HttpClient _desktop = null!, _admin = null!;
    private string _adminPassword = "";

    public async Task InitializeAsync()
    {
        if (CreateServer() is not { } server)
            return;
        Server = server;
        (_desktop, _installation, _apiKey, _adminPassword) = await Server.RegisterV2Async();
        (_admin, _) = await Server.LoginV2Async(_apiKey, "admin", _adminPassword);
    }

    public async Task DisposeAsync()
    {
        if (Server is null)
            return;
        Server.Dispose();
        await CleanupAsync();
    }

    private async Task<HttpResponseMessage> LoginRawAsync(string login, string password, string? apiKey = null)
    {
        var client = Server.CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey ?? _apiKey);
        return await client.PostAsJsonAsync(ApiV2.Routes.Login, new LoginRequest(login, password, "Test-PC"), Api.Json);
    }

    private static async Task<ProblemDto> ProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        res.StatusCode.Should().Be(status);
        var problem = (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!;
        problem.Code.Should().Be(code);
        return problem;
    }

    private async Task<UserDto> CreateUserAsync(string login, string password = "parol-123", UserRole role = UserRole.Buxgalter)
    {
        var res = await _admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest(login, "Sinov " + login, role, password), Api.Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<UserDto>(Api.Json))!;
    }

    private async Task<T> DbAsync<T>(Func<ServerDb, Task<T>> query)
    {
        using var scope = Server.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ServerDb>());
    }

    private async Task FailAsync(string login, int times)
    {
        for (var i = 0; i < times; i++)
            await ProblemAsync(await LoginRawAsync(login, "noto'g'ri-parol"), HttpStatusCode.Unauthorized, ProblemCodes.InvalidCredentials);
    }

    private static async Task<ProblemDto> LockedAsync(HttpResponseMessage res, int minutes)
    {
        var problem = await ProblemAsync(res, HttpStatusCode.TooManyRequests, ProblemCodes.AccountLocked);
        problem.Detail.Should().Be(minutes.ToString(System.Globalization.CultureInfo.InvariantCulture), "Detail — necha daqiqa qoldi");
        res.Headers.RetryAfter!.Delta.Should().BePositive();
        return problem;
    }

    protected async Task Lock_starts_at_one_minute_doubles_to_fifteen_and_success_resets_it()
    {
        var sardor = await CreateUserAsync("sardor");
        var rowVersion = sardor.RowVersion;

        await FailAsync("sardor", AuthEndpoints.MaxFailedLogins - 1);
        var fifth = await LoginRawAsync("sardor", "noto'g'ri-parol");
        fifth.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromMinutes(1));
        await LockedAsync(fifth, 1);
        await LockedAsync(await LoginRawAsync("sardor", "parol-123"), 1); // qulf davomida to'g'ri parol ham — 429
        (await LoginRawAsync("admin", _adminPassword)).StatusCode.Should().Be(HttpStatusCode.OK, "boshqa hisob qulflanmaydi");
        for (var i = 0; i < 7; i++)
            await ProblemAsync(await LoginRawAsync("yo'q-login", "x"), HttpStatusCode.Unauthorized, ProblemCodes.InvalidCredentials); // borligi bildirilmaydi

        // Qulf tugagach (kirilmagan) har yangi xato — ikki barobar: 2, 4, 8, 15, 15
        foreach (var (previous, next) in new[] { (1, 2), (2, 4), (4, 8), (8, 15), (15, 15) })
        {
            Server.Clock.Advance(TimeSpan.FromMinutes(previous) - TimeSpan.FromSeconds(1));
            await LockedAsync(await LoginRawAsync("sardor", "parol-123"), 1); // oldingi qulf hali tugamagan
            Server.Clock.Advance(TimeSpan.FromSeconds(1));
            await LockedAsync(await LoginRawAsync("sardor", "noto'g'ri-parol"), next);
            await LockedAsync(await LoginRawAsync("sardor", "parol-123"), next);
        }

        // Qulf tugadi — to'g'ri kirish hisoblagich va darajani nollaydi: keyingi qulf yana 5 xatodan, 1 daqiqa
        Server.Clock.Advance(TimeSpan.FromMinutes(15));
        (await LoginRawAsync("sardor", "parol-123")).StatusCode.Should().Be(HttpStatusCode.OK);
        await FailAsync("sardor", AuthEndpoints.MaxFailedLogins - 1);
        await LockedAsync(await LoginRawAsync("sardor", "noto'g'ri-parol"), 1);

        // Audit (har qulf); hisob qatori o'zgarmagan — eski rowVersion bilan tahrir 409 emas (PG: xmin)
        var audit = await DbAsync(db => db.AuditLog.Where(a => a.Entity == "User" && a.Field == "Locked").OrderBy(a => a.Id).ToListAsync());
        audit.Select(a => a.NewValue).Should().Equal(new[] { 1, 2, 4, 8, 15, 15, 1 }.Select(m => $"sardor — {m} daqiqa"));
        audit.Should().AllSatisfy(a => a.EntityId.Should().Be(sardor.Id));
        (await _admin.PatchAsJsonAsync(ApiV2.Routes.User(sardor.Id), new UpdateUserRequest(Name: "Sinov Sardor", RowVersion: rowVersion), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK, "qulf hisoblagichi hisob qatoriga yozilmaydi");
    }

    protected async Task Password_set_and_operator_reset_unlock()
    {
        var sardor = await CreateUserAsync("sardor");
        await FailAsync("sardor", AuthEndpoints.MaxFailedLogins - 1);
        await LockedAsync(await LoginRawAsync("sardor", "x-x-x-x-x"), 1);

        // Admin boshqa hisobga parol o'rnatadi — qulf ochiladi
        (await _admin.PostAsJsonAsync(ApiV2.Routes.UserPassword(sardor.Id), new SetPasswordRequest("yangi-parol-1"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await LoginRawAsync("sardor", "yangi-parol-1")).StatusCode.Should().Be(HttpStatusCode.OK);
        await FailAsync("sardor", 1); // daraja ham nollangan — bitta xato darhol qulflamaydi

        // Operator (CLI) admin parolini tiklaydi — qulflangan admin ham kiradi
        await FailAsync("admin", AuthEndpoints.MaxFailedLogins - 1);
        await LockedAsync(await LoginRawAsync("admin", "x-x-x-x-x"), 1);
        using var scope = Server.Services.CreateScope();
        var output = new StringWriter();
        (await AdminCli.RunAsync(["admin", "reset-password", "--installation", _installation.ToString()],
            scope.ServiceProvider.GetRequiredService<ServerDb>(), Server.Clock, output)).Should().Be(AdminCli.Ok);
        var password = output.ToString().Split('\n').Single(l => l.StartsWith("Parol: ", StringComparison.Ordinal))["Parol: ".Length..].Trim();
        (await LoginRawAsync("admin", password)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    protected async Task New_passwords_need_eight_chars_old_short_ones_still_log_in()
    {
        ApiV2.MinPasswordLength.Should().Be(8);
        (await ProblemAsync(await _admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("nodir", "x", UserRole.Rahbar, "1234567"), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation)).Title.Should().Contain("8");
        var nodir = await CreateUserAsync("nodir", "12345678");
        (await ProblemAsync(await _admin.PostAsJsonAsync(ApiV2.Routes.UserPassword(nodir.Id), new SetPasswordRequest("1234567"), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.Validation)).Title.Should().Contain("8");

        // Eski o'rnatmadagi 4 belgili PIN (bazada) — kirish ishlaydi
        await DbAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == nodir.Id);
            user.PasswordHash = PasswordHasher.Hash("1234");
            await db.SaveChangesAsync();
            return 0;
        });
        (await LoginRawAsync("nodir", "1234")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    protected async Task Own_password_change_needs_the_current_password_even_for_admin()
    {
        var adminId = (await (await LoginRawAsync("admin", _adminPassword)).Content.ReadFromJsonAsync<LoginResponse>(Api.Json))!.User.Id;
        await ProblemAsync(await _admin.PostAsJsonAsync(ApiV2.Routes.UserPassword(adminId), new SetPasswordRequest("yangi-parol-1"), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.InvalidCredentials);
        await ProblemAsync(await _admin.PostAsJsonAsync(ApiV2.Routes.UserPassword(adminId), new SetPasswordRequest("yangi-parol-1", "xato-parol"), Api.Json),
            HttpStatusCode.Forbidden, ProblemCodes.InvalidCredentials);
        (await _admin.PostAsJsonAsync(ApiV2.Routes.UserPassword(adminId), new SetPasswordRequest("yangi-parol-1", _adminPassword), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await LoginRawAsync("admin", "yangi-parol-1")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Boshqa hisobga — joriy parolsiz
        var sardor = await CreateUserAsync("sardor");
        (await _admin.PostAsJsonAsync(ApiV2.Routes.UserPassword(sardor.Id), new SetPasswordRequest("boshqa-parol-1"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    protected async Task Old_hash_is_upgraded_on_successful_login()
    {
        PasswordHasher.DefaultIterations.Should().Be(600_000);
        var sardor = await CreateUserAsync("sardor");
        (await DbAsync(db => db.Users.Where(u => u.Id == sardor.Id).Select(u => u.PasswordHash).SingleAsync())).Should().StartWith("pbkdf2-sha256$600000$");
        var old = PasswordHasher.Hash("parol-123", 100_000);
        await DbAsync(db => db.Users.Where(u => u.Id == sardor.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, old)));

        await FailAsync("sardor", 1);
        (await DbAsync(db => db.Users.Where(u => u.Id == sardor.Id).Select(u => u.PasswordHash).SingleAsync())).Should().Be(old, "xato parol — qayta xeshlanmaydi");
        (await LoginRawAsync("sardor", "parol-123")).StatusCode.Should().Be(HttpStatusCode.OK);
        var upgraded = await DbAsync(db => db.Users.Where(u => u.Id == sardor.Id).Select(u => u.PasswordHash).SingleAsync());
        upgraded.Should().StartWith("pbkdf2-sha256$600000$");
        PasswordHasher.NeedsRehash(upgraded).Should().BeFalse();
        (await LoginRawAsync("sardor", "parol-123")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DbAsync(db => db.Users.Where(u => u.Id == sardor.Id).Select(u => u.PasswordHash).SingleAsync())).Should().Be(upgraded, "bir marta");
    }

    protected async Task Session_has_a_seven_day_absolute_limit()
    {
        await CreateUserAsync("sardor");
        var (session, login) = await Server.LoginV2Async(_apiKey, "sardor", "parol-123");
        var created = Server.Clock.GetUtcNow();
        login.ExpiresAt.Should().Be(created + ApiV2.SessionLifetime);

        // Har 11 soatda ishlatiladi — 7 kungacha uzayadi, chegaradan oshmaydi
        while (Server.Clock.GetUtcNow() + TimeSpan.FromHours(11) < created + V2AuthFilter.MaxSessionAge)
        {
            Server.Clock.Advance(TimeSpan.FromHours(11));
            (await session.GetAsync(ApiV2.Routes.Periods)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        var (admin, _) = await Server.LoginV2Async(_apiKey, "admin", _adminPassword); // _admin sessiyasi kunlar davomida ishlatilmagan — tugagan
        var expires = (await admin.GetFromJsonAsync<List<SessionDto>>(ApiV2.Routes.Sessions, Api.Json))!.Single(s => s.UserLogin == "sardor").ExpiresAt;
        expires.Should().Be(created + V2AuthFilter.MaxSessionAge, "uzaytirish mutlaq chegaradan oshmaydi");

        Server.Clock.Advance(created + V2AuthFilter.MaxSessionAge - Server.Clock.GetUtcNow());
        await ProblemAsync(await session.GetAsync(ApiV2.Routes.Periods), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired);
        (await LoginRawAsync("sardor", "parol-123")).StatusCode.Should().Be(HttpStatusCode.OK, "qayta kirish — yangi sessiya");
    }

    protected async Task Session_works_only_with_the_key_it_was_opened_with()
    {
        var code = (await (await Server.AdminAsync(_desktop, _installation))
            .PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(ClientKind.Desktop), Api.Json)
            .ContinueWith(t => t.Result.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json)).Unwrap())!.Code;
        var join = await Server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(_installation, code, "Kassa-PC", ClientKind.Desktop), Api.Json);
        join.EnsureSuccessStatusCode();
        var secondKey = (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;

        var login = (await (await LoginRawAsync("admin", _adminPassword)).Content.ReadFromJsonAsync<LoginResponse>(Api.Json))!;
        HttpClient With(string key)
        {
            var client = Server.CreateClient();
            client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, key);
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", login.Token);
            return client;
        }
        (await ProblemAsync(await With(secondKey).GetAsync(ApiV2.Routes.Users), HttpStatusCode.Unauthorized, ProblemCodes.SessionExpired))
            .Title.Should().Contain("boshqa kompyuter");
        (await With(_apiKey).GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.OK, "o'z kaliti bilan ishlaydi");
        (await LoginRawAsync("admin", _adminPassword, secondKey)).StatusCode.Should().Be(HttpStatusCode.OK, "ikkinchi kompyuterda o'z sessiyasi");
    }
}

public sealed class AccountSecurityTests : AccountSecurityScenarios
{
    protected override TestServer CreateServer() => new() { Settings = Settings };

    [Fact] public Task Lock_starts_at_one_minute_doubles_to_fifteen_and_success_resets_it_() => Lock_starts_at_one_minute_doubles_to_fifteen_and_success_resets_it();
    [Fact] public Task Password_set_and_operator_reset_unlock_() => Password_set_and_operator_reset_unlock();
    [Fact] public Task New_passwords_need_eight_chars_old_short_ones_still_log_in_() => New_passwords_need_eight_chars_old_short_ones_still_log_in();
    [Fact] public Task Own_password_change_needs_the_current_password_even_for_admin_() => Own_password_change_needs_the_current_password_even_for_admin();
    [Fact] public Task Old_hash_is_upgraded_on_successful_login_() => Old_hash_is_upgraded_on_successful_login();
    [Fact] public Task Session_has_a_seven_day_absolute_limit_() => Session_has_a_seven_day_absolute_limit();
    [Fact] public Task Session_works_only_with_the_key_it_was_opened_with_() => Session_works_only_with_the_key_it_was_opened_with();
}

/// <summary>PostgreSQL'da: hisob qatori versiyasi — <c>xmin</c>; qulf hisoblagichi uni o'zgartirmasligi shu yerda haqiqiy tekshiriladi.</summary>
public sealed class AccountSecurityPostgresTests : AccountSecurityScenarios
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer() => string.IsNullOrWhiteSpace(Admin)
        ? null
        : new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString) { Settings = Settings };

    protected override async Task CleanupAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact] public Task Lock_starts_at_one_minute_doubles_to_fifteen_and_success_resets_it_() => Lock_starts_at_one_minute_doubles_to_fifteen_and_success_resets_it();
    [PostgresFact] public Task Password_set_and_operator_reset_unlock_() => Password_set_and_operator_reset_unlock();
    [PostgresFact] public Task New_passwords_need_eight_chars_old_short_ones_still_log_in_() => New_passwords_need_eight_chars_old_short_ones_still_log_in();
    [PostgresFact] public Task Own_password_change_needs_the_current_password_even_for_admin_() => Own_password_change_needs_the_current_password_even_for_admin();
    [PostgresFact] public Task Old_hash_is_upgraded_on_successful_login_() => Old_hash_is_upgraded_on_successful_login();
    [PostgresFact] public Task Session_has_a_seven_day_absolute_limit_() => Session_has_a_seven_day_absolute_limit();
    [PostgresFact] public Task Session_works_only_with_the_key_it_was_opened_with_() => Session_works_only_with_the_key_it_was_opened_with();
}

/// <summary>
/// B4 (1i): login limiti IP + login juftligi bo'yicha — hammasi bitta IP'dan (Docker shlyuzi kabi, soxta X-Forwarded-For'siz): bir hisobga
/// hujum boshqa hisobni 429 ga tushirmaydi; bitta IP'dan juda ko'p TURLI login — qo'pol umumiy chegara. Limiter xotirada — SQLite yetarli.
/// </summary>
public sealed class LoginThrottleTests
{
    private static async Task<HttpResponseMessage> LoginAsync(TestServer server, string apiKey, string login, string password)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        return await client.PostAsJsonAsync(ApiV2.Routes.Login, new LoginRequest(login, password, "Test-PC"), Api.Json);
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage res) =>
        res.Content.Headers.ContentLength is 0 ? null : (await res.Content.ReadAsStringAsync()) is { Length: > 0 } body && body.Contains(ProblemCodes.AccountLocked)
            ? ProblemCodes.AccountLocked
            : null;

    [Fact]
    public async Task Attack_on_one_login_does_not_block_another_login_from_the_same_ip()
    {
        using var server = new TestServer(); // sukut: juftlikka daqiqasiga 10, IP'ga 60
        var (_, _, apiKey, password) = await server.RegisterV2Async();
        var (admin, _) = await server.LoginV2Async(apiKey, "admin", password);
        (await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("buxgalter", "Sinov", UserRole.Buxgalter, "parol-123"), Api.Json))
            .EnsureSuccessStatusCode();

        var statuses = new List<(HttpStatusCode Status, string? Code)>();
        for (var i = 0; i < LoginThrottle.DefaultPermits + 2; i++)
        {
            var res = await LoginAsync(server, apiKey, i % 2 == 0 ? "buxgalter" : "  BuxGalter ", "noto'g'ri-parol"); // bir juftlik
            statuses.Add((res.StatusCode, await CodeAsync(res)));
        }
        statuses.Take(AuthEndpoints.MaxFailedLogins - 1).Should().OnlyContain(s => s.Status == HttpStatusCode.Unauthorized);
        statuses.Skip(AuthEndpoints.MaxFailedLogins - 1).Take(LoginThrottle.DefaultPermits - AuthEndpoints.MaxFailedLogins + 1)
            .Should().OnlyContain(s => s.Status == HttpStatusCode.TooManyRequests && s.Code == ProblemCodes.AccountLocked);
        statuses.Skip(LoginThrottle.DefaultPermits).Should().OnlyContain(s => s.Status == HttpStatusCode.TooManyRequests && s.Code == null,
            "juftlik limiti to'ldi (kodsiz 429)");

        (await LoginAsync(server, apiKey, "admin", password)).StatusCode.Should().Be(HttpStatusCode.OK, "boshqa login — o'z hisobi");
        (await LoginAsync(server, apiKey, "yo'q", "x")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Many_different_logins_from_one_ip_hit_the_coarse_ip_limit()
    {
        using var server = new TestServer { Settings = new Dictionary<string, string> { [LoginThrottle.IpPermitsSetting] = "6" } };
        var (_, _, apiKey, _) = await server.RegisterV2Async();
        for (var i = 0; i < 6; i++)
            (await LoginAsync(server, apiKey, $"login-{i}", "x")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync(server, apiKey, "login-6", "x")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "IP bo'yicha qo'pol chegara");
    }
}
