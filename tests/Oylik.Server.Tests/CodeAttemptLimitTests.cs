using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Oylik.Contracts;
using Xunit;

namespace Oylik.Server.Tests;

/// <summary>
/// B4 (N1): juftlash va JOIN limiti so'rov tanasidagi InstallationId bo'yicha — hammasi bitta IP'dan (Docker shlyuzi kabi, soxta
/// X-Forwarded-For'siz). Boshqa (soxta) o'rnatma bilan hujum haqiqiy o'rnatmani bloklamaydi; shu o'rnatmaga 6-xato — 429.
/// Limiter xotirada — SQLite yetarli.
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
}
