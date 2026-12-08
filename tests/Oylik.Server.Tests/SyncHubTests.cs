using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Oylik.Contracts;
using Oylik.Contracts.V2;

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
        (await desktop.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode(); // 0.3.4: kalitning birinchi aloqasi (Devices) — hubdan oldin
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

    /// <summary>
    /// 0.3.4 (E2, E5): JOIN → Devices turtkisi (desktop «Kompyuterlar» darhol yangilanadi); shu kompyuterdan qayta ulanishda almashgan
    /// kalitning hub ulanishi uziladi, sessiyalar yopilgani uchun Users turtkisi.
    /// </summary>
    [Fact]
    public async Task Join_nudges_devices_and_a_replaced_key_loses_its_hub_connection()
    {
        var (main, installationId) = await _server.RegisterAsync("Asosiy");
        var admin = await _server.AdminAsync(main); // kirish (Users turtkisi) — hubdan oldin
        (await admin.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode(); // 0.3.4: asosiy kalitning birinchi aloqasi (Devices) ham
        async Task<string> JoinAsync()
        {
            var code = (await (await admin.PostAsync(Api.Routes.JoinCodes(installationId), null)).Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
            var res = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
                new JoinInstallationRequest(installationId, code, "Kassa-PC", ClientKind.Desktop, "0123456789abcdef0123456789abcdef"), Api.Json);
            res.EnsureSuccessStatusCode();
            return (await res.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
        }
        var (_, nudges) = await ConnectAsync(KeyOf(main));

        var first = await JoinAsync();
        new[] { (await NextAsync(nudges)).Topic, (await NextAsync(nudges)).Topic }.Should().BeEquivalentTo([SyncTopic.Employees, SyncTopic.Devices]);
        await NoneAsync(nudges);

        var (oldHub, _) = await ConnectAsync(first);
        var closed = new TaskCompletionSource();
        oldHub.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await JoinAsync();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10)); // almashgan kalit — hub ulanishi uzildi
        new[] { (await NextAsync(nudges)).Topic, (await NextAsync(nudges)).Topic, (await NextAsync(nudges)).Topic }
            .Should().BeEquivalentTo([SyncTopic.Users, SyncTopic.Employees, SyncTopic.Devices]);
    }

    /// <summary>
    /// 0.3.4 (E5): bo'sh turgan desktop so'rov yubormaydi — hub ulanishi bor kalitning LastSeenAt'ini fon yangilaydi (kalitga daqiqada bir
    /// marta); ulanish uzilgach yangilanmaydi — desktop «Kompyuterlar»da oflayn bo'ladi.
    /// </summary>
    [Fact]
    public async Task Hub_connected_key_is_seen_without_requests_until_it_disconnects()
    {
        var (main, installationId) = await _server.RegisterAsync();
        (await main.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode(); // ko'rindi (birinchi aloqa) — keyin 10 daqiqa jim
        var (hub, nudges) = await ConnectAsync(KeyOf(main));
        var watcher = _server.Services.GetServices<IHostedService>().OfType<HubPresenceWatcher>().Single();
        async Task<DateTimeOffset?> SeenAsync()
        {
            using var scope = _server.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ServerDb>().ApiKeys.AsNoTracking()
                .Where(k => k.InstallationId == installationId).Select(k => k.LastSeenAt).SingleAsync();
        }

        _server.Clock.Advance(TimeSpan.FromMinutes(10));
        await watcher.TouchAsync(CancellationToken.None);
        var seen = _server.Clock.GetUtcNow();
        (await SeenAsync()).Should().Be(seen, "ulanish ochiq — so'rovsiz ham aloqada");
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Devices), "10 daqiqa jim edi — oflayndan qaytdi");
        _server.Clock.Advance(TimeSpan.FromSeconds(30));
        await watcher.TouchAsync(CancellationToken.None);
        (await SeenAsync()).Should().Be(seen, "kalitga daqiqada bir marta yoziladi");
        _server.Clock.Advance(TimeSpan.FromMinutes(2));
        await watcher.TouchAsync(CancellationToken.None);
        (await SeenAsync()).Should().Be(seen = _server.Clock.GetUtcNow(), "daqiqalik yozuv");
        await NoneAsync(nudges); // onlayn edi — turtki faqat qaytishda

        await hub.StopAsync();
        var connections = _server.Services.GetRequiredService<HubConnections>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (connections.ConnectedKeys().Count > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        _server.Clock.Advance(TimeSpan.FromMinutes(10));
        await watcher.TouchAsync(CancellationToken.None);
        (await SeenAsync()).Should().Be(seen, "uzilgan — yangilanmaydi");
    }

    private async Task<string> JoinKeyAsync(HttpClient admin, Guid installationId, ClientKind kind, string name)
    {
        var code = (await (await admin.PostAsJsonAsync(Api.Routes.JoinCodes(installationId), new CreateJoinCodeRequest(kind), Api.Json))
            .Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var res = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(installationId, code, name, kind), Api.Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
    }

    /// <summary>
    /// 0.3.4: kalitning birinchi aloqasi (JOIN'dan keyingi birinchi so'rov — agent v1, desktop v2) va oflayndan qaytishi
    /// (<see cref="ApiKeyAuth.OnlineWithin"/>dan ortiq jim) — Devices turtkisi: desktop «Kompyuterlar» «hali ulanmagan»/«oflayn»da qolib
    /// ketmaydi. Har daqiqalik yozuvda va onlayn paytda turtki yo'q.
    /// </summary>
    [Fact]
    public async Task First_contact_and_return_after_silence_nudge_devices_once()
    {
        var (main, installationId, _, password) = await _server.RegisterV2Async("Asosiy");
        var admin = await _server.AdminAsync(main);
        var agentKey = await JoinKeyAsync(admin, installationId, ClientKind.Agent, "Ombor (agent)");
        var desktopKey = await JoinKeyAsync(admin, installationId, ClientKind.Desktop, "Kassa-PC");
        var (desktop, _) = await _server.LoginV2Async(desktopKey, "admin", password); // kirish kalitni «ko'rmaydi»
        var agent = _server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, agentKey);
        var (_, nudges) = await ConnectAsync(KeyOf(main));

        (await agent.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode();
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Devices), "agentning birinchi aloqasi");
        (await desktop.GetAsync(ApiV2.Routes.Periods)).EnsureSuccessStatusCode();
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Devices), "desktopning (v2) birinchi aloqasi");

        (await agent.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode();
        _server.Clock.Advance(TimeSpan.FromMinutes(2));
        (await agent.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode(); // daqiqalik yozuv — onlayn edi
        (await desktop.GetAsync(ApiV2.Routes.Periods)).EnsureSuccessStatusCode();
        await NoneAsync(nudges);

        _server.Clock.Advance(ApiKeyAuth.OnlineWithin + TimeSpan.FromSeconds(1));
        (await agent.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode();
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Devices), "oflayndan qaytdi");
        (await agent.GetAsync(Api.Routes.Employees)).EnsureSuccessStatusCode();
        await NoneAsync(nudges);
    }

    /// <summary>0.3.4: faqat hub orqali ulangan, hali so'rov yubormagan kalit — fon yozuvi ham birinchi aloqa sifatida Devices turtkisi beradi.</summary>
    [Fact]
    public async Task Hub_only_key_first_seen_by_the_watcher_nudges_devices()
    {
        var (main, installationId) = await _server.RegisterAsync("Asosiy");
        var kassaKey = await JoinKeyAsync(await _server.AdminAsync(main), installationId, ClientKind.Desktop, "Kassa-PC");
        var (_, nudges) = await ConnectAsync(KeyOf(main)); // JOIN turtkilari hubdan oldin yuborilgan — kanal bo'sh
        await ConnectAsync(kassaKey); // hubga ulanish kalitni «ko'rmaydi»
        await NoneAsync(nudges);
        var watcher = _server.Services.GetServices<IHostedService>().OfType<HubPresenceWatcher>().Single();

        await watcher.TouchAsync(CancellationToken.None);
        (await NextAsync(nudges)).Should().Be(new SyncNudge(SyncTopic.Devices), "kassa kaliti birinchi marta ko'rindi");
        await watcher.TouchAsync(CancellationToken.None);
        await NoneAsync(nudges);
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
