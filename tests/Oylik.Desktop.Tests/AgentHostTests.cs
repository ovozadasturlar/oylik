extern alias agent;

using Microsoft.Extensions.Hosting;
using Oylik.Data;
using Oylik.Data.Agent;
using AgentHost = agent::Oylik.Agent.AgentHost;
using AgentLaunch = agent::Oylik.Agent.AgentLaunch;
using AgentStatusFeed = agent::Oylik.Agent.AgentStatusFeed;
using AgentPipeFeed = agent::Oylik.Agent.AgentPipeFeed;
using LaunchMode = agent::Oylik.Agent.LaunchMode;
using ServiceInstaller = agent::Oylik.Agent.ServiceInstaller;
using SettingsOnStart = agent::Oylik.Agent.SettingsOnStart;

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
        var machinePipe = "Oylik.Agent.Test." + Guid.NewGuid().ToString("N");
        using var host = AgentHost.Build(paths, store, feed, ["--home", _home, "--service"], windowsService: false, mode: "Service", machineName: machinePipe);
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
            var machine = await new AgentPipeClient(machinePipe).PingAsync(TimeSpan.FromSeconds(10));
            machine.Should().NotBeNull("A1: dvigatelning kompyuter bo'yicha kanali ham ochiq");
            machine!.Home.Should().Be(_home, "tray dvigatel papkasini shundan oladi");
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

    /// <summary>Testdagi qulflar: <see cref="Held"/> — boshqa jarayon ushlab turgan nomlar; olingani Dispose'gacha band.</summary>
    private sealed class FakeLocks(params string[] held) : IInstanceLocks
    {
        public HashSet<string> Held { get; } = [.. held];

        public IDisposable? TryAcquire(string name) => Held.Add(name) ? new Release(() => Held.Remove(name)) : null;

        public bool IsHeld(string name) => Held.Contains(name);

        private sealed class Release(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    private const string E = MachineLocks.Engine, T = MachineLocks.Tray;

    /// <summary>
    /// 0.3.4 A1: bitta kompyuterda bitta dvigatel va bitta tray. Band qulflar (boshqa jarayon) → rejim; aniq bayroqli takror — jim chiqish,
    /// argumentsiz takror — ishlab turgan trayga «Sozlamalar…».
    /// </summary>
    [Theory]
    [InlineData(new string[0], new string[0], LaunchMode.Combined, false, false)]
    [InlineData(new string[0], new[] { E }, LaunchMode.TrayRemote, true, false)]          // xizmat ishlayapti, tray yo'q → tray + Sozlamalar
    [InlineData(new string[0], new[] { E, T }, LaunchMode.Forward, false, false)]         // agent ishlayapti → trayga «Sozlamalar…», chiqish
    [InlineData(new string[0], new[] { T }, LaunchMode.Headless, false, true)]            // xizmat to'xtagan, --tray qolgan → ikonasiz dvigatel
    [InlineData(new[] { "--no-tray" }, new string[0], LaunchMode.Headless, false, false)]
    [InlineData(new[] { "--no-tray" }, new[] { E }, LaunchMode.Quit, false, false)]
    [InlineData(new[] { "--service" }, new string[0], LaunchMode.Service, false, false)]
    [InlineData(new[] { "--service" }, new[] { T }, LaunchMode.Service, false, false)]   // tray — dvigatel emas
    [InlineData(new[] { "--service" }, new[] { E }, LaunchMode.Quit, false, false)]       // mustaqil agent ishlayapti → xizmat chiqadi
    [InlineData(new[] { "--tray" }, new[] { E }, LaunchMode.TrayRemote, false, false)]
    [InlineData(new[] { "--tray" }, new[] { E, T }, LaunchMode.Quit, false, false)]       // ikkinchi tray yo'q (Startup takrori — jim)
    public void Launch_plan_allows_one_engine_and_one_tray_per_computer(string[] args, string[] held, LaunchMode mode, bool openSettings, bool forward)
    {
        var locks = new FakeLocks(held);
        using var plan = AgentLaunch.Plan(args, locks);
        plan.Mode.Should().Be(mode);
        plan.OpenSettings.Should().Be(openSettings);
        plan.ForwardSettings.Should().Be(forward);
        var engine = mode is LaunchMode.Combined or LaunchMode.Headless or LaunchMode.Service;
        (plan.EngineLock is not null).Should().Be(engine, "dvigatel faqat qulf bilan ishlaydi");
        (plan.TrayLock is not null).Should().Be(mode is LaunchMode.Combined or LaunchMode.TrayRemote, "tray faqat qulf bilan");
        if (mode is LaunchMode.Quit or LaunchMode.Forward)
            locks.Held.Should().BeEquivalentTo(held, "takror jarayon hech narsani ushlab qolmaydi");
        plan.Dispose();
        locks.Held.Should().BeEquivalentTo(held, "jarayon tugasa qulflar bo'shaydi");
    }

    /// <summary>
    /// A1 (haqiqiy mutex, test nom maydoni): e2e'dagi holat — turli <c>--home</c> bilan ikkinchi agent ikkinchi dvigatel bo'lmaydi;
    /// birinchisi yopilgach yana ishga tushadi.
    /// </summary>
    [Fact]
    public void Second_agent_with_another_home_does_not_start_a_second_engine()
    {
        var locks = new MachineLocks("Test." + Guid.NewGuid().ToString("N") + ".");
        var first = AgentLaunch.Plan(["--home", Path.Combine(_home, "a")], locks);
        first.Mode.Should().Be(LaunchMode.Combined);
        using (var second = AgentLaunch.Plan(["--home", Path.Combine(_home, "b")], locks))
            second.Mode.Should().Be(LaunchMode.Forward, "boshqa papka — baribir shu kompyuter");
        using (var service = AgentLaunch.Plan(["--service", "--home", Path.Combine(_home, "c")], locks))
            service.Mode.Should().Be(LaunchMode.Quit);
        first.Dispose();
        using var again = AgentLaunch.Plan(["--home", Path.Combine(_home, "b")], locks);
        again.Mode.Should().Be(LaunchMode.Combined);
    }

    /// <summary>A1: mustaqil agent ishlab turganda <c>--install-service</c> — tushunarli xabar (xizmatning o'zi ishlayotgan bo'lsa — sc xabari).</summary>
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, "Combined", true)]
    [InlineData(true, "Headless", true)]
    [InlineData(true, null, true)]       // qulf band, kanal javob bermadi
    [InlineData(true, "Service", false)]
    public void Install_service_is_refused_while_a_standalone_agent_runs(bool engineHeld, string? engineMode, bool refused) =>
        ServiceInstaller.StandaloneRunning(new FakeLocks(engineHeld ? new[] { E } : []), engineMode).Should().Be(refused);

    /// <summary>
    /// A2: ishga tushishda Sozlamalar (Server bo'limi) faqat dvigatel sozlamani yuklab birinchi holatni bergach va agent ulanmagan bo'lsa
    /// ochiladi; holat kelmaguncha (yuklanmagan store — bo'sh sozlama «ulanmagan» ko'rinadi) ochilmaydi; so'ralgan bo'lsa — darhol; bir marta.
    /// </summary>
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, null, true)]
    [InlineData(true, true, true)]
    public void Settings_open_on_start_only_after_the_engine_status_says_not_joined(bool requested, bool? joined, bool opens)
    {
        var feed = new AgentStatusFeed();
        var opened = new List<bool>();
        using var gate = new SettingsOnStart(feed, requested, opened.Add);
        opened.Should().HaveCount(requested ? 1 : 0, "holat kelmaguncha faqat so'ralgan bo'lsa ochiladi");
        feed.Publish(AgentStatus.Initial with { TerminalError = "baza band" }); // worker xatosi — hali tick yo'q
        if (joined is { } j)
            feed.Publish(new AgentStatus { ServerConfigured = j, UpdatedAt = DateTimeOffset.UnixEpoch });
        opened.Should().HaveCount(opens ? 1 : 0);
        if (opens && !requested)
            opened.Should().ContainSingle().Which.Should().BeFalse("sabab — ulanmagan");

        // Qaror birinchi haqiqiy holatda, bir marta: keyin «ulanmagan» holat kelsa ham oyna qayta ochilmaydi (qaror hali bo'lmagan bo'lsa — endi ochiladi).
        feed.Publish(new AgentStatus { ServerConfigured = false, UpdatedAt = DateTimeOffset.UnixEpoch.AddSeconds(5) });
        opened.Should().HaveCount(joined == true && !requested ? 0 : 1);
    }

    /// <summary>
    /// A2, 0.3.4 e2e topilmasi: birlashgan rejimda tray worker agent.json ni yuklashidan oldin ochiladi. Ulangan agentda ham qaror
    /// yuklanmagan (bo'sh) sozlamadan qilinsa oyna har ishga tushishda chiqardi. Haqiqiy host (worker); tray qarori host'dan OLDIN
    /// (eng yomon tartib) — oyna faqat dvigatel holati «ulanmagan» desa ochiladi. Server — javob bermaydigan manzil (ulangan, lekin oflayn).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Joined_agent_does_not_open_settings_on_start_before_its_config_loads(bool joined)
    {
        var paths = new AppPaths(_home);
        paths.EnsureCreated();
        if (joined)
        {
            using var setup = new AgentStore(paths);
            await setup.OpenAsync();
            await setup.SaveConfigAsync(c => c.WithServer(null, "http://127.0.0.1:9"));
            setup.Secrets.SetServerApiKey("test-agent-key");
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        using var store = new AgentStore(paths);
        var feed = new AgentStatusFeed();
        var opened = new List<bool>();
        using var gate = new SettingsOnStart(feed, requested: false, opened.Add);
        store.IsOpen.Should().BeFalse();
        store.ServerConfigured.Should().BeFalse("sozlama hali yuklanmagan — eski qaror shuni o'qib ulangan agentda ham oynani ochardi");
        opened.Should().BeEmpty();

        using var host = AgentHost.Build(paths, store, feed, ["--home", _home, "--no-tray"], windowsService: false, mode: "Headless",
            machineName: "Oylik.Agent.Test." + Guid.NewGuid().ToString("N"));
        await host.StartAsync();
        try
        {
            await WaitAsync(() => feed.Current.UpdatedAt is not null, "worker birinchi tick");
            feed.Current.ServerConfigured.Should().Be(joined);
            store.ServerConfigured.Should().Be(joined, "worker yuklagach");
            opened.Should().HaveCount(joined ? 0 : 1, joined ? "ulangan agent — oyna ochilmaydi" : "ulanmagan — Server bo'limi ochiladi");
        }
        finally
        {
            await host.StopAsync();
        }
    }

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
