using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Xunit;

namespace Oylik.Server.Tests;

/// <summary>
/// B4 (N1): juftlash va JOIN limiti so'rov tanasidagi InstallationId bo'yicha — hammasi bitta IP'dan (Docker shlyuzi kabi, soxta
/// X-Forwarded-For'siz). Boshqa (soxta) o'rnatma bilan hujum haqiqiy o'rnatmani bloklamaydi; shu o'rnatmaga 6-xato — 429.
/// InstallationId'siz juftlash — IP va umumiy chegara. Limiter xotirada — SQLite yetarli (parallel poyga — <see cref="CodeAttemptRaceScenarios"/>).
/// </summary>
public sealed class CodeAttemptLimitTests : IDisposable
{
    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    private Task<HttpResponseMessage> JoinAsync(Guid installationId, string code) =>
        _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(installationId, code, "2-zavod"), Api.Json);

    private Task<HttpResponseMessage> PairAsync(Guid? installationId, string code) =>
        _server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, code, "Qorovul-1"), Api.Json);

    private async Task<string> JoinCodeAsync(HttpClient desktop, Guid installationId)
    {
        var res = await (await _server.AdminAsync(desktop, installationId)).PostAsync(Api.Routes.JoinCodes(installationId), null);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
    }

    /// <summary>100 urinish: yarmi har safar yangi GUID, yarmi bitta soxta GUID; noma'lumlar — umumiy qo'pol chegara (60), so'ng 429.</summary>
    private static async Task<List<HttpStatusCode>> ForeignAttackAsync(Func<Guid, string, Task<HttpResponseMessage>> attempt)
    {
        var fake = Guid.NewGuid();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 100; i++)
            statuses.Add((await attempt(i % 2 == 0 ? Guid.NewGuid() : fake, $"{i:000000}")).StatusCode);
        statuses.Take(CodeAttemptLimiter.DefaultUnknownPermits).Should().OnlyContain(s => s == HttpStatusCode.BadRequest);
        statuses.Skip(CodeAttemptLimiter.DefaultUnknownPermits).Should().OnlyContain(s => s == HttpStatusCode.TooManyRequests);
        return statuses;
    }

    [Fact]
    public async Task Join_attack_with_foreign_installation_ids_does_not_block_the_real_installation()
    {
        var (main, id) = await _server.RegisterAsync();
        await ForeignAttackAsync(JoinAsync);

        (await JoinAsync(id, await JoinCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK, "haqiqiy o'rnatma — o'z hisobi");
        (await PairAsync(id, await _server.PairingCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Pair_attack_with_foreign_installation_ids_does_not_block_the_real_installation()
    {
        var (main, id) = await _server.RegisterAsync();
        await ForeignAttackAsync((installationId, code) => PairAsync(installationId, code));

        (await PairAsync(id, await _server.PairingCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK, "QR'dagi haqiqiy o'rnatma");
        (await JoinAsync(id, await JoinCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Sixth_join_failure_on_the_same_installation_is_rejected_others_are_not()
    {
        var (main, id) = await _server.RegisterAsync();
        var (other, otherId) = await _server.RegisterAsync("Boshqa");
        var code = await JoinCodeAsync(main, id);

        for (var i = 0; i < CodeAttemptLimiter.DefaultPermits; i++)
            (await JoinAsync(id, $"{i:000000}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var sixth = await JoinAsync(id, "999999");
        sixth.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        sixth.Headers.RetryAfter!.Delta.Should().BePositive();
        (await JoinAsync(id, code)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "limit to'lgan — to'g'ri kod ham, oyna tugaguncha");

        (await JoinAsync(otherId, await JoinCodeAsync(other, otherId))).StatusCode.Should().Be(HttpStatusCode.OK, "boshqa o'rnatma — o'z hisobi");
        (await PairAsync(id, await _server.PairingCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK, "juftlash — alohida hisob");
    }

    [Fact]
    public async Task Sixth_pair_failure_on_the_same_installation_is_rejected_others_are_not()
    {
        var (main, id) = await _server.RegisterAsync();
        var (other, otherId) = await _server.RegisterAsync("Boshqa");
        var code = await _server.PairingCodeAsync(main, id);

        // Muvaffaqiyatli urinish sanalmaydi: 5 ta xatodan oldin bitta to'g'ri juftlash
        (await PairAsync(id, code)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PairAsync(id, code)).StatusCode.Should().Be(HttpStatusCode.Conflict, "ishlatilgan kod — xato hisobiga");
        for (var i = 1; i < CodeAttemptLimiter.DefaultPermits; i++)
            (await PairAsync(id, $"{i:000000}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PairAsync(id, "999999")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await PairAsync(id, await _server.PairingCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        (await PairAsync(otherId, await _server.PairingCodeAsync(other, otherId))).StatusCode.Should().Be(HttpStatusCode.OK, "boshqa o'rnatma");
        (await JoinAsync(id, await JoinCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK, "JOIN — alohida hisob");
    }

    /// <summary>Test ulanish IP'si — <see cref="Header"/> sarlavhasidan (ForwardedHeaders'dan oldin). Hujjat manzillari: 192.0.2.x, 198.51.100.x.</summary>
    private sealed class TestRemoteIp : IStartupFilter
    {
        public const string Header = "X-Test-Ip";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                if (http.Request.Headers.TryGetValue(Header, out var ip))
                    http.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
                return nextMiddleware(http);
            });
            next(app);
        };
    }

    private static async Task<HttpResponseMessage> ManualPairAsync(TestServer server, string ip, string code)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Api.Routes.PairDevice)
        {
            Content = JsonContent.Create(new PairDeviceRequest(null, code, "Qorovul-1"), options: Api.Json),
        };
        req.Headers.Add(TestRemoteIp.Header, ip);
        return await server.CreateClient().SendAsync(req);
    }

    /// <summary>
    /// InstallationId'siz (qo'lda kiritish): IP bo'yicha 5/daq VA umumiy 60/daq — IP aylantirish (IPv6, ko'p proksi) bilan ham cheksiz
    /// emas. IP limitidan o'tmagan urinish umumiy hisobni yemaydi. QR yo'li (InstallationId bilan) — alohida hisob.
    /// </summary>
    [Fact]
    public async Task Manual_pair_without_installation_id_is_limited_per_ip_and_globally()
    {
        using var server = new TestServer { ExtraServices = s => s.AddSingleton<IStartupFilter>(new TestRemoteIp()) };
        var (main, id) = await server.RegisterAsync();

        var oneIp = new List<HttpStatusCode>();
        for (var i = 0; i < 20; i++)
            oneIp.Add((await ManualPairAsync(server, "192.0.2.10", $"{i:000000}")).StatusCode);
        oneIp.Take(CodeAttemptLimiter.DefaultPermits).Should().OnlyContain(s => s == HttpStatusCode.BadRequest);
        oneIp.Skip(CodeAttemptLimiter.DefaultPermits).Should().OnlyContain(s => s == HttpStatusCode.TooManyRequests, "bitta IP — 5 urinish");
        (await ManualPairAsync(server, "192.0.2.11", "000000")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "boshqa IP — o'z hisobi");

        // Umumiy: 60 dan 6 tasi ishlatildi (IP limitida rad etilgan 15 tasi sanalmaydi) — yana 54 ta turli IP, so'ng yangi IP ham 429
        var used = CodeAttemptLimiter.DefaultPermits + 1;
        for (var i = 0; i < CodeAttemptLimiter.DefaultManualPermits - used; i++)
            (await ManualPairAsync(server, $"198.51.100.{i + 1}", "000000")).StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{i}-IP");
        var global = await ManualPairAsync(server, "198.51.100.250", "000000");
        global.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "umumiy chegara — IP aylantirish yordam bermaydi");
        global.Headers.RetryAfter!.Delta.Should().BePositive();

        await server.PairAsync(main, id); // QR'dagi InstallationId bilan — alohida hisob
    }

    /// <summary>
    /// Parallel cheklov to'la (o'lcham 1, joyni test ushlab turadi): JOIN va juftlash DB'ga bormasdan 429 (Retry-After 1) — noma'lum
    /// o'rnatmalar hisobi ham, kodlar ham, IP hisobi ham yeyilmaydi. Bo'shagach ketma-ket so'rovlar (xato javoblar ham) joyni qaytaradi.
    /// </summary>
    [Fact]
    public async Task Full_concurrency_gate_rejects_before_the_database()
    {
        using var server = new TestServer { Settings = new Dictionary<string, string> { [CodeAttemptLimiter.ConcurrencySetting] = "1" } };
        var (main, id) = await server.RegisterAsync();
        var joinRes = await (await server.AdminAsync(main, id)).PostAsync(Api.Routes.JoinCodes(id), null);
        var joinCode = (await joinRes.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var pairCode = await server.PairingCodeAsync(main, id);
        Task<HttpResponseMessage> Join(Guid installationId, string code) =>
            server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(installationId, code, "2-zavod"), Api.Json);
        Task<HttpResponseMessage> Pair(Guid? installationId, string code) =>
            server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, code, "Qorovul-1"), Api.Json);

        var limiter = server.Services.GetRequiredService<CodeAttemptLimiter>();
        using (var held = limiter.TryEnter())
        {
            held.Should().NotBeNull();
            limiter.TryEnter().Should().BeNull("o'lcham 1 — joy band");
            var busy = await Join(id, joinCode);
            busy.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(1));
            (await Pair(id, pairCode)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await Pair(null, pairCode)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            for (var i = 0; i < 70; i++)
                (await Join(Guid.NewGuid(), "000000")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        // Band paytidagi 70 so'rov o'rnatma tekshiruviga (DB) yetmagan — noma'lum o'rnatmalar hisobi to'liq
        for (var i = 0; i < CodeAttemptLimiter.DefaultUnknownPermits; i++)
            (await Join(Guid.NewGuid(), "000000")).StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{i + 1}-noma'lum");
        (await Join(Guid.NewGuid(), "000000")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // O'lcham 1: har so'rov joyni qaytaradi (xato javobda ham); kodlar ishlatilmagan, IP hisobi yeyilmagan
        (await Pair(id, "000000")).StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
        (await Pair(null, "000000")).StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
        (await Pair(id, pairCode)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Join(id, joinCode)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}

/// <summary>
/// B4 (N1, poyga): kod tekshiruvidan OLDIN atomik band qilish — parallel so'rovlar ham limit ichida (avval faqat qarab, DB'dan keyin
/// sanalardi: 1000 parallel JOIN → PG'da 373 tekshiruv). Natija sanoq bilan (400 lar soni), vaqtsiz; soat — FakeClock (oyna tugamaydi).
/// </summary>
public abstract class CodeAttemptRaceScenarios : IAsyncLifetime
{
    protected TestServer Server = null!;

    private const int Attempts = 300;

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public Task InitializeAsync()
    {
        if (CreateServer() is { } server)
            Server = server;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (Server is null)
            return;
        Server.Dispose();
        await CleanupAsync();
    }

    private Task<HttpResponseMessage> JoinAsync(Guid installationId, string code) =>
        Server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(installationId, code, "2-zavod"), Api.Json);

    private Task<HttpResponseMessage> PairAsync(Guid installationId, string code) =>
        Server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, code, "Qorovul-1"), Api.Json);

    private async Task<string> JoinCodeAsync(HttpClient desktop, Guid installationId)
    {
        var res = await (await Server.AdminAsync(desktop, installationId)).PostAsync(Api.Routes.JoinCodes(installationId), null);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
    }

    /// <summary>300 parallel noto'g'ri kod: kod faqat 5 marta tekshiriladi (400), qolgani 429; so'ng haqiqiy kod ham 429 (oyna tugaguncha).</summary>
    private static async Task WrongCodesInParallelAsync(Func<string, Task<HttpResponseMessage>> attempt, string realCode)
    {
        var codes = Enumerable.Range(0, Attempts).Select(i => $"{i:000000}").Where(c => c != realCode).ToList();
        var statuses = (await Task.WhenAll(codes.Select(attempt))).Select(r => r.StatusCode).ToList();

        statuses.Should().NotContain(HttpStatusCode.InternalServerError, "to'lqin DB hovuzini to'ldirmaydi (parallel cheklov)");
        statuses.Should().OnlyContain(s => s == HttpStatusCode.BadRequest || s == HttpStatusCode.TooManyRequests);
        statuses.Count(s => s == HttpStatusCode.BadRequest).Should().Be(CodeAttemptLimiter.DefaultPermits,
            "parallel so'rovlar ham band qilish bilan — o'rnatmaga oynada 5 kod tekshiruvi");
        (await attempt(realCode)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "limit to'lgan — haqiqiy kod ham, oyna tugaguncha");
    }

    protected async Task Parallel_wrong_join_codes_are_checked_at_most_five_times()
    {
        var (main, id) = await Server.RegisterAsync();
        await WrongCodesInParallelAsync(code => JoinAsync(id, code), await JoinCodeAsync(main, id));
    }

    protected async Task Parallel_wrong_pair_codes_are_checked_at_most_five_times()
    {
        var (main, id) = await Server.RegisterAsync();
        await WrongCodesInParallelAsync(code => PairAsync(id, code), await Server.PairingCodeAsync(main, id));
    }

    /// <summary>Muvaffaqiyat sanalmaydi (band qilish qaytariladi): bir daqiqada 10 juftlash va 10 JOIN — hammasi 200; limit keyin ham to'liq.</summary>
    protected async Task Ten_successes_in_a_minute_are_not_counted()
    {
        var (main, id) = await Server.RegisterAsync();
        for (var i = 0; i < 10; i++)
            (await PairAsync(id, await Server.PairingCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK, $"{i + 1}-juftlash");
        for (var i = 0; i < 10; i++)
            (await JoinAsync(id, await JoinCodeAsync(main, id))).StatusCode.Should().Be(HttpStatusCode.OK, $"{i + 1}-JOIN");

        for (var i = 0; i < CodeAttemptLimiter.DefaultPermits; i++)
            (await PairAsync(id, $"{i:000000}")).StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
        (await PairAsync(id, "999999")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "xatolar baribir sanaladi");
    }
}

public sealed class CodeAttemptRaceTests : CodeAttemptRaceScenarios
{
    protected override TestServer CreateServer() => new();

    [Fact] public Task Parallel_wrong_join_codes_are_checked_at_most_five_times_() => Parallel_wrong_join_codes_are_checked_at_most_five_times();
    [Fact] public Task Parallel_wrong_pair_codes_are_checked_at_most_five_times_() => Parallel_wrong_pair_codes_are_checked_at_most_five_times();
    [Fact] public Task Ten_successes_in_a_minute_are_not_counted_() => Ten_successes_in_a_minute_are_not_counted();
}

public sealed class CodeAttemptRacePostgresTests : CodeAttemptRaceScenarios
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

    [PostgresFact] public Task Parallel_wrong_join_codes_are_checked_at_most_five_times_() => Parallel_wrong_join_codes_are_checked_at_most_five_times();
    [PostgresFact] public Task Parallel_wrong_pair_codes_are_checked_at_most_five_times_() => Parallel_wrong_pair_codes_are_checked_at_most_five_times();
    [PostgresFact] public Task Ten_successes_in_a_minute_are_not_counted_() => Ten_successes_in_a_minute_are_not_counted();
}
