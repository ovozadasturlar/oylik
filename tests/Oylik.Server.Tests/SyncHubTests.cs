using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;

namespace Oylik.Server.Tests;

/// <summary>Bosqich 4: SignalR "turtki" huby — ApiKey bilan ulanish, o'rnatma guruhi, o'zgarishdan keyin Nudge.</summary>
public sealed class SyncHubTests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private readonly List<HubConnection> _hubs = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var hub in _hubs)
            await hub.DisposeAsync();
        _server.Dispose();
    }

    /// <summary>Test serverga LongPolling bilan ulanish (TestServer WebSocket'siz); token — ApiKey.</summary>
    private async Task<(HubConnection Hub, ChannelReader<SyncNudge> Nudges)> ConnectAsync(string? apiKey)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_server.Server.BaseAddress, Api.Routes.SyncHub), o =>
            {
                o.HttpMessageHandlerFactory = _ => _server.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult(apiKey);
            })
            .AddJsonProtocol(o =>
            {
                foreach (var c in Api.Json.Converters)
                    o.PayloadSerializerOptions.Converters.Add(c);
                o.PayloadSerializerOptions.PropertyNamingPolicy = Api.Json.PropertyNamingPolicy;
            })
            .Build();
        _hubs.Add(hub);
        var channel = Channel.CreateUnbounded<SyncNudge>();
        hub.On<SyncNudge>(SyncHubMethods.Nudge, n => channel.Writer.TryWrite(n));
        await hub.StartAsync();
        return (hub, channel.Reader);
    }

    private static string KeyOf(HttpClient desktop) => desktop.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).Single();

    private static async Task<SyncNudge> NextAsync(ChannelReader<SyncNudge> nudges)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await nudges.ReadAsync(cts.Token);
    }

    private static async Task NoneAsync(ChannelReader<SyncNudge> nudges)
    {
        await Task.Delay(300);
        nudges.TryRead(out var extra).Should().BeFalse($"kutilmagan turtki: {extra}");
    }

    [Fact]
    public async Task Changes_nudge_the_installation_group_after_commit()
    {
        var (desktop, installationId) = await _server.RegisterAsync();
        var (_, nudges) = await ConnectAsync(KeyOf(desktop));

        // Xodimlar: o'zgarish bor → Employees; xuddi shu ro'yxat qayta → turtki yo'q
        var olim = TestServer.Employee("Олим ака");
        await TestServer.PutEmployeesAsync(desktop, olim);
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Employees));
        await TestServer.PutEmployeesAsync(desktop, olim);
        await NoneAsync(nudges);

        // Voqea → Events(lastSeq); takror (dublikat) → turtki yo'q
        var evt = new AttendanceEventDto(Guid.NewGuid(), olim.Id, AttendanceType.In, DateTimeOffset.UtcNow, null);
        (await desktop.PostAsJsonAsync(Api.Routes.Events, new[] { evt }, Api.Json)).EnsureSuccessStatusCode();
        var events = await NextAsync(nudges);
        events.Topic.Should().Be(SyncTopic.Events);
        var page = (await desktop.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0", Api.Json))!;
        events.Seq.Should().Be(page.LastSeq, "turtki commit'dan keyin — klient shu Seq'ni darhol o'qiy oladi");
        (await desktop.PostAsJsonAsync(Api.Routes.Events, new[] { evt }, Api.Json)).EnsureSuccessStatusCode();
        await NoneAsync(nudges);

        // Bekor qilish → Events(yangi Seq)
        (await desktop.PostAsJsonAsync(Api.Routes.VoidEvent(evt.Id), new VoidEventRequest("xato"), Api.Json)).EnsureSuccessStatusCode();
        (await NextAsync(nudges)).Should().Match<SyncNudge>(n => n.Topic == SyncTopic.Events && n.Seq > events.Seq);

        // Qurilma bog'lash va uzish → Devices
        var (_, deviceId) = await _server.PairAsync(desktop, installationId);
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Devices));
        (await (await _server.AdminAsync(desktop)).PostAsync($"/api/devices/{deviceId}/deactivate", null)).EnsureSuccessStatusCode();
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Devices));
    }

    [Fact]
    public async Task Other_installation_gets_nothing_but_joined_site_shares_the_group()
    {
        var (main, installationId) = await _server.RegisterAsync("Asosiy");
        var (other, _) = await _server.RegisterAsync("Boshqa korxona");

        // 2-zavod shu o'rnatmaga ulanadi (alohida ApiKey, bir InstallationId — Bosqich 3)
        var code = (await (await (await _server.AdminAsync(main)).PostAsync(Api.Routes.JoinCodes(installationId), null))
            .Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = (await (await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(installationId, code, "2-zavod"), Api.Json)).Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!;

        var (_, siteTwo) = await ConnectAsync(join.ApiKey);
        var (_, stranger) = await ConnectAsync(KeyOf(other));

        await TestServer.PutEmployeesAsync(main, TestServer.Employee("Санжар"));
        (await NextAsync(siteTwo)).Should().Be(new SyncNudge(SyncTopic.Employees), "1-zavoddagi o'zgarish 2-zavodga ham boradi");
        await NoneAsync(stranger);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("noto'g'ri-kalit")]
    public async Task Wrong_or_missing_key_is_rejected(string? key)
    {
        var act = () => ConnectAsync(key);
        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Phone_device_token_cannot_join_the_hub()
    {
        var (desktop, installationId) = await _server.RegisterAsync();
        var code = await _server.PairingCodeAsync(desktop, installationId);
        var res = await _server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, code, "Qorovul"), Api.Json);
        var token = (await res.Content.ReadFromJsonAsync<PairDeviceResponse>(Api.Json))!.DeviceToken;
        var act = () => ConnectAsync(token);
        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Broken_hub_never_breaks_the_request()
    {
        // Hub konteksti ishlamasa ham (masalan, ichki xato) endpoint muvaffaqiyatli qaytadi — turtki best-effort.
        using var scope = _server.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SyncNotifier>()
            .Invoking(n => n.Nudge(Guid.NewGuid(), SyncTopic.All)).Should().NotThrow();
        var (desktop, _) = await _server.RegisterAsync();
        await TestServer.PutEmployeesAsync(desktop, TestServer.Employee("Сардор"));
    }
}
