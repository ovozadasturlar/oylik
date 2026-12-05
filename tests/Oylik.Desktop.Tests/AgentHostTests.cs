extern alias agent;

using Microsoft.Extensions.Hosting;
using Oylik.Data;
using Oylik.Data.Agent;
using AgentHost = agent::Oylik.Agent.AgentHost;
using AgentLaunch = agent::Oylik.Agent.AgentLaunch;
using AgentStatusFeed = agent::Oylik.Agent.AgentStatusFeed;
using AgentPipeFeed = agent::Oylik.Agent.AgentPipeFeed;
using LaunchMode = agent::Oylik.Agent.LaunchMode;

namespace Oylik.Desktop.Tests;

/// <summary>
/// Bosqich 8 §4: xizmat rejimi — Host (worker + pipe serveri) scratch papkada, sozlamasiz; tray tomoni (AgentPipeFeed) holatni pipe'dan oladi,
/// «wake» yetadi; jarayon rejimi qarori (argumentsiz + xizmat ishlayapti → faqat tray).
/// </summary>
public sealed class AgentHostTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-agent-host-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Host_runs_worker_and_pipe_server_and_remote_feed_sees_status()
    {
        var paths = new AppPaths(_home);
        paths.EnsureCreated();
        using var store = new AgentStore(paths);
        var feed = new AgentStatusFeed();
        using var host = AgentHost.Build(paths, store, feed, ["--home", _home, "--service"], windowsService: false, mode: "Service");
        await host.StartAsync();
        try
        {
            await WaitAsync(() => feed.Current.UpdatedAt is not null, "worker birinchi tick");
            feed.Current.TerminalEnabled.Should().BeFalse("agent.json bo'sh andoza — terminal yo'q");
            feed.Current.ServerConfigured.Should().BeFalse();
            File.Exists(Path.Combine(_home, AgentConfigFile.FileName)).Should().BeTrue("xizmat agent.json andozasini yaratadi");

            var client = new AgentPipeClient(AgentPipe.NameFor(paths));
            var ping = await client.PingAsync(TimeSpan.FromSeconds(10));
            ping.Should().NotBeNull();
            ping!.Mode.Should().Be("Service");
            var status = await client.GetStatusAsync(TimeSpan.FromSeconds(10));
            status.Should().NotBeNull();
            status!.UpdatedAt.Should().Be(feed.Current.UpdatedAt);

            // Tray tomoni (alohida jarayon o'rnida): feed pipe'dan to'ladi; RequestRefresh → wake.
            var remote = new AgentStatusFeed();
            using var pipeFeed = new AgentPipeFeed(AgentPipe.NameFor(paths), remote);
            pipeFeed.Start();
            await WaitAsync(() => remote.Current.UpdatedAt is not null, "tray holatni pipe'dan oladi");
            remote.ServiceReachable.Should().BeTrue();
            var before = feed.Current.UpdatedAt;
            remote.RequestRefresh();
            await WaitAsync(() => feed.Current.UpdatedAt > before, "wake → xizmat darhol tick qiladi");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Remote_feed_marks_service_unreachable_when_no_server()
    {
        var remote = new AgentStatusFeed();
        using var pipeFeed = new AgentPipeFeed("Oylik.Agent.Test.yoq." + Guid.NewGuid().ToString("N"), remote);
        pipeFeed.Start();
        await WaitAsync(() => !remote.ServiceReachable, "xizmat yo'q — belgi");
        remote.Current.UpdatedAt.Should().BeNull("holat kelmadi");
    }

    [Theory]
    [InlineData(new string[0], false, true, LaunchMode.Combined)]
    [InlineData(new string[0], true, true, LaunchMode.TrayRemote)]   // xizmat ishlayapti → faqat tray
    [InlineData(new string[0], false, false, LaunchMode.TrayRemote)] // boshqa worker mutexni ushlab turibdi
    [InlineData(new[] { "--no-tray" }, false, true, LaunchMode.Headless)]
    [InlineData(new[] { "--no-tray" }, true, true, LaunchMode.TrayRemote)]
    [InlineData(new[] { "--service" }, false, true, LaunchMode.Service)]
    [InlineData(new[] { "--service" }, true, true, LaunchMode.Service)]
    [InlineData(new[] { "--tray" }, false, true, LaunchMode.TrayRemote)]
    public void Launch_mode_is_decided_from_flags_pipe_and_lock(string[] args, bool pipeReachable, bool lockFree, LaunchMode expected) =>
        AgentLaunch.Decide(args, pipeReachable, lockFree).Should().Be(expected);

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), because);
            await Task.Delay(50);
        }
    }
}
