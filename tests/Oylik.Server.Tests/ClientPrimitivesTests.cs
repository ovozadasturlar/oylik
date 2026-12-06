using System.Net;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Data.Sync;
using Oylik.Data.Terminal;

namespace Oylik.Server.Tests;

/// <summary>
/// Agent (oy-agent 5-bo'lak) foydalanadigan umumiy qurilmalar: <see cref="ServerClient.SendAsync{T}(HttpMethod,string,object?,CancellationToken)"/>
/// (v2 yo'llari, ProblemDto kodi bilan xato) va <see cref="HikTerminalClient.GetTimeAsync"/> (ISAPI /System/time).
/// </summary>
public sealed class ClientPrimitivesTests : IDisposable
{
    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    private ServerClient Client(string? apiKey) => new("http://localhost", apiKey, _server.CreateClient());

    private async Task<(ServerClient Agent1, ServerClient Agent2)> AgentsAsync()
    {
        var (desktop, installation) = await _server.RegisterAsync();
        var key = desktop.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).Single();
        var desktopClient = new ServerClient("http://localhost", key, await _server.AdminHttpAsync(key)); // B4 (1b): admin sessiyasi
        async Task<ServerClient> JoinAsync(string name) =>
            Client((await Client(null).JoinAsync(installation, (await desktopClient.CreateJoinCodeAsync(installation, ClientKind.Agent)).Code, name, ClientKind.Agent)).ApiKey);
        return (await JoinAsync("Agent 1"), await JoinAsync("Agent 2"));
    }

    [Fact]
    public async Task SendAsync_calls_v2_routes_and_maps_problem_codes()
    {
        var (agent1, agent2) = await AgentsAsync();
        var config = new List<TerminalConfigDto> { new("SN-1", "Asosiy", TerminalMode.Auto, true) };

        var views = await agent1.SendAsync<List<TerminalViewDto>>(HttpMethod.Put, ApiV2.Routes.Terminals, config);
        views.Should().ContainSingle(v => v.Config.Name == "Asosiy" && v.OwnerAgentName == "Agent 1");

        // 204 — javobsiz variant ham, generik ham (default)
        var status = new List<TerminalStatusV2Dto> { new("SN-1", true, null, null, 0, 0, 0, Guid.NewGuid()) };
        await agent1.SendAsync(HttpMethod.Post, ApiV2.Routes.TerminalStatus, status);
        (await agent1.SendAsync<object>(HttpMethod.Post, ApiV2.Routes.TerminalStatus, status)).Should().BeNull();

        var owned = await FluentActions.Awaiting(() => agent2.SendAsync<List<TerminalViewDto>>(HttpMethod.Put, ApiV2.Routes.Terminals, config))
            .Should().ThrowAsync<ServerException>();
        owned.Which.Status.Should().Be(HttpStatusCode.Conflict);
        owned.Which.Code.Should().Be(ProblemCodes.TerminalOwned);
        owned.Which.Message.Should().Be("Terminal boshqa agentga biriktirilgan.");

        var noKey = await FluentActions.Awaiting(() => Client(null).SendAsync(HttpMethod.Post, ApiV2.Routes.TerminalTaps, new List<TapDto>()))
            .Should().ThrowAsync<ServerException>();
        noKey.Which.Status.Should().Be(HttpStatusCode.Unauthorized);
        noKey.Which.Code.Should().BeNull("v1 AuthFilter ProblemDto kodsiz");
    }

    private static HikTerminalClient Terminal(FakeHikTerminal fake) => new("http://192.0.2.10", "admin", "x", new HttpClient(fake));

    [Theory]
    [InlineData("2026-10-12T08:01:30+05:00", "2026-10-12T03:01:30Z")]
    [InlineData("2026-10-12T03:01:30Z", "2026-10-12T03:01:30Z")]
    public async Task GetTimeAsync_reads_local_time_with_offset(string localTime, string utc)
    {
        var time = await Terminal(new FakeHikTerminal { LocalTime = localTime }).GetTimeAsync();
        time.UtcDateTime.Should().Be(DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime);
    }

    [Theory]
    [InlineData("2026-10-12T08:01:30")]   // offsetsiz — qaysi zona ekani noma'lum
    [InlineData("ertaga")]
    [InlineData(null)]                     // 404
    public async Task GetTimeAsync_rejects_unusable_answers(string? localTime)
    {
        await FluentActions.Awaiting(() => Terminal(new FakeHikTerminal { LocalTime = localTime }).GetTimeAsync())
            .Should().ThrowAsync<TerminalException>();
    }

    [Fact]
    public async Task GetTimeAsync_offline_terminal_is_a_terminal_error()
    {
        await FluentActions.Awaiting(() => Terminal(new FakeHikTerminal { Online = false }).GetTimeAsync())
            .Should().ThrowAsync<TerminalException>();
    }
}
