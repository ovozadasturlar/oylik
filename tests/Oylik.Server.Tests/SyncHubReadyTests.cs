using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Data.Sync;

namespace Oylik.Server.Tests;

/// <summary>
/// <see cref="SyncHubMethods.Ready"/>: ulanish va guruhga qo'shilish orasidagi turtki yo'qolmaydi. Server guruhga sekin qo'shadi
/// (<see cref="SlowHubJoin"/>) — klient «ulangan» deb hisoblagan zahoti yuborilgan turtki baribir yetishi kerak.
/// Bu yerda agent kanali (<see cref="RealtimeChannel"/> — Oylik.Data.Sync); desktopniki — Client.Tests.
/// </summary>
public sealed class SyncHubReadyTests : IDisposable
{
    private static readonly TimeSpan Join = TimeSpan.FromMilliseconds(700);
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var d in _disposables)
            d.Dispose();
    }

    private TestServer Server(bool withoutReady = false)
    {
        var server = new TestServer { ExtraServices = SlowHubJoin.Services(Join, withoutReady) };
        _disposables.Add(server);
        return server;
    }

    private static string KeyOf(HttpClient desktop) => desktop.DefaultRequestHeaders.GetValues(Api.ApiKeyHeader).Single();

    private static async Task<SyncNudge> NextAsync(ChannelReader<SyncNudge> nudges)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await nudges.ReadAsync(cts.Token);
    }

    [Fact]
    public async Task Hub_ready_returns_only_after_the_connection_joined_its_group()
    {
        var server = Server();
        var (desktop, installationId) = await server.RegisterAsync();
        var key = KeyOf(desktop);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(server.Server.BaseAddress, Api.Routes.SyncHub), o =>
            {
                o.HttpMessageHandlerFactory = _ => server.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(key);
            })
            .AddJsonProtocol(o =>
            {
                foreach (var c in Api.Json.Converters)
                    o.PayloadSerializerOptions.Converters.Add(c);
                o.PayloadSerializerOptions.PropertyNamingPolicy = Api.Json.PropertyNamingPolicy;
            })
            .Build();
        var nudges = Channel.CreateUnbounded<SyncNudge>();
        hub.On<SyncNudge>(SyncHubMethods.Nudge, n => nudges.Writer.TryWrite(n));

        var started = DateTimeOffset.UtcNow;
        await hub.StartAsync();
        await hub.InvokeAsync(SyncHubMethods.Ready);
        (DateTimeOffset.UtcNow - started).Should().BeGreaterThanOrEqualTo(Join - TimeSpan.FromMilliseconds(50),
            "Ready hub metodi OnConnectedAsync (guruhga qo'shilish) tugagach bajariladi");

        server.Services.GetRequiredService<SyncNotifier>().Nudge(installationId, SyncTopic.Employees);
        (await NextAsync(nudges.Reader)).Should().Be(new SyncNudge(SyncTopic.Employees));
    }

    [Fact]
    public async Task Agent_channel_is_connected_only_when_nudges_already_arrive()
    {
        var server = Server();
        var (desktop, installationId) = await server.RegisterAsync();
        var log = new List<string>();
        await using var channel = new RealtimeChannel(_ => server.Server.CreateHandler(), HttpTransportType.LongPolling, log.Add);
        var nudges = Channel.CreateUnbounded<SyncNudge>();
        channel.Nudged += n => nudges.Writer.TryWrite(n);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifier = server.Services.GetRequiredService<SyncNotifier>();
        // Klient «ulandi» deb bilgan ZAHOTI (catch-up sinxronidan ham oldin) server turtki yuboradi
        channel.StateChanged += (_, state) =>
        {
            if (state == RealtimeState.Connected)
            {
                notifier.Nudge(installationId, SyncTopic.Events, 7);
                connected.TrySetResult();
            }
        };

        await channel.EnsureAsync(server.Server.BaseAddress.ToString(), KeyOf(desktop), enabled: true);

        channel.State.Should().Be(RealtimeState.Connected, string.Join("; ", log));
        connected.Task.IsCompleted.Should().BeTrue();
        (await NextAsync(nudges.Reader)).Should().Be(new SyncNudge(SyncTopic.Events, 7), "guruhga qo'shilmasdan Connected bo'lmaydi");
    }

    [Fact]
    public async Task Agent_channel_still_connects_to_an_old_server_without_ready()
    {
        var server = Server(withoutReady: true);
        var (desktop, installationId) = await server.RegisterAsync();
        var log = new List<string>();
        await using var channel = new RealtimeChannel(_ => server.Server.CreateHandler(), HttpTransportType.LongPolling, log.Add);
        var nudges = Channel.CreateUnbounded<SyncNudge>();
        channel.Nudged += n => nudges.Writer.TryWrite(n);

        await channel.EnsureAsync(server.Server.BaseAddress.ToString(), KeyOf(desktop), enabled: true);

        channel.State.Should().Be(RealtimeState.Connected, "eski server bilan moslik — Ready xatosi yutiladi");
        log.Should().ContainSingle(l => l.Contains("Ready", StringComparison.Ordinal) && l.Contains("eski", StringComparison.Ordinal));
        // Guruhga baribir qo'shiladi (kechroq) — turtkilar keladi
        await Task.Delay(Join + TimeSpan.FromMilliseconds(300));
        server.Services.GetRequiredService<SyncNotifier>().Nudge(installationId, SyncTopic.Employees);
        (await NextAsync(nudges.Reader)).Should().Be(new SyncNudge(SyncTopic.Employees));
    }
}
