using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Server;
using Oylik.Server.Tests;

namespace Oylik.Client.Tests;

/// <summary>
/// Desktop real-time kanali (<see cref="RealtimeChannel"/>) va <see cref="SyncHubMethods.Ready"/>: server guruhga sekin qo'shsa ham
/// (<see cref="SlowHubJoin"/>) «ulangan» bo'lgan zahoti yuborilgan turtki yetadi; eski server (Ready yo'q) bilan ham ulanadi.
/// </summary>
public sealed class RealtimeReadyTests : IDisposable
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
    public async Task Connected_only_when_nudges_already_arrive()
    {
        var server = Server();
        var (desktop, installationId) = await server.RegisterAsync();
        var log = new List<string>();
        await using var channel = new RealtimeChannel(_ => server.Server.CreateHandler(), HttpTransportType.LongPolling, log.Add);
        var nudges = Channel.CreateUnbounded<SyncNudge>();
        channel.Nudged += n => nudges.Writer.TryWrite(n);
        var notifier = server.Services.GetRequiredService<SyncNotifier>();
        channel.StateChanged += (_, state) =>
        {
            if (state == RealtimeState.Connected)
                notifier.Nudge(installationId, SyncTopic.Employees);
        };

        await channel.EnsureAsync(server.Server.BaseAddress.ToString(), KeyOf(desktop), enabled: true);

        channel.State.Should().Be(RealtimeState.Connected, string.Join("; ", log));
        (await NextAsync(nudges.Reader)).Should().Be(new SyncNudge(SyncTopic.Employees), "guruhga qo'shilmasdan Connected bo'lmaydi");
    }

    [Fact]
    public async Task Old_server_without_ready_still_connects()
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
        await Task.Delay(Join + TimeSpan.FromMilliseconds(300));
        server.Services.GetRequiredService<SyncNotifier>().Nudge(installationId, SyncTopic.Employees);
        (await NextAsync(nudges.Reader)).Should().Be(new SyncNudge(SyncTopic.Employees));
    }
}
