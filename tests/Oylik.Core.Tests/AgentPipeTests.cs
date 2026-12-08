using Oylik.Data.Agent;

namespace Oylik.Core.Tests;

/// <summary>Bosqich 8 §4: xizmat ↔ tray named pipe protokoli — status/wake/ping, xizmat yo'q bo'lsa null (otilmaydi), nom baza yo'lidan.</summary>
public sealed class AgentPipeTests
{
    [Fact]
    public async Task Client_gets_status_wakes_and_pings_the_server()
    {
        var name = "Oylik.Agent.Test." + Guid.NewGuid().ToString("N");
        var status = new AgentStatus { TerminalEnabled = true, TerminalConnected = true, TodayEvents = 7, ServerConfigured = true, Language = "ru", WaitingTerminals = 2, ConfigError = "agent.json 3-qator: x", UpdatedAt = DateTimeOffset.UtcNow };
        var wakes = 0;
        var log = new List<string>();
        using var server = new AgentPipeServer(name, () => status, () => Interlocked.Increment(ref wakes), "Service", log.Add);
        server.Start();
        var client = new AgentPipeClient(name);

        var got = await client.GetStatusAsync(TimeSpan.FromSeconds(10));
        got.Should().NotBeNull();
        got!.TodayEvents.Should().Be(7);
        got.TerminalConnected.Should().BeTrue();
        got.Language.Should().Be("ru");
        got.WaitingTerminals.Should().Be(2);
        got.ConfigError.Should().Be("agent.json 3-qator: x");
        got.Health.Should().Be(status.Health, "hisoblangan maydon qabul tomonida qayta hisoblanadi");

        (await client.WakeAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        (await client.WakeAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        wakes.Should().Be(2);

        var ping = await client.PingAsync(TimeSpan.FromSeconds(10));
        ping.Should().NotBeNull();
        ping!.Pid.Should().Be(Environment.ProcessId);
        ping.Mode.Should().Be("Service");
        (await client.IsReachableAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();

        // Ketma-ket bir nechta ulanish — har biri bitta so'rov; server yashab qoladi.
        for (var i = 0; i < 5; i++)
            (await client.GetStatusAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
        log.Should().BeEmpty("xatosiz");
    }

    /// <summary>0.3.4 A1: tray kanali — <c>settings</c> oynani ochadi (takror ishga tushirish shuni so'raydi); UI'siz jarayon — false; ping papkani aytadi.</summary>
    [Fact]
    public async Task Settings_command_reaches_the_tray_and_ping_tells_the_home()
    {
        var name = "Oylik.Agent.Test." + Guid.NewGuid().ToString("N");
        var opened = 0;
        using var tray = new AgentPipeServer(name, () => new AgentStatus(), () => { }, "Tray", settings: () => Interlocked.Increment(ref opened), home: @"D:\sinovgent");
        tray.Start();
        var client = new AgentPipeClient(name);

        (await client.OpenSettingsAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        opened.Should().Be(1);
        (await client.PingAsync(TimeSpan.FromSeconds(10)))!.Home.Should().Be(@"D:\sinovgent");

        var engineName = "Oylik.Agent.Test." + Guid.NewGuid().ToString("N");
        using var engine = new AgentPipeServer(engineName, () => new AgentStatus(), () => { }, "Service");
        engine.Start();
        (await new AgentPipeClient(engineName).OpenSettingsAsync(TimeSpan.FromSeconds(10))).Should().BeFalse("xizmatda oyna yo'q");
        (await new AgentPipeClient("Oylik.Agent.Test.yoq." + Guid.NewGuid().ToString("N")).OpenSettingsAsync(TimeSpan.FromMilliseconds(500)))
            .Should().BeFalse("tray yo'q");
        AgentPipe.TrayName.Should().NotBe(AgentPipe.EngineName).And.NotContain("\\", "kompyuter bo'yicha — papkadan mustaqil");
    }

    [Fact]
    public async Task Missing_server_yields_null_quickly_and_names_derive_from_db_path()
    {
        var client = new AgentPipeClient("Oylik.Agent.Test.yoq." + Guid.NewGuid().ToString("N"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        (await client.GetStatusAsync(TimeSpan.FromMilliseconds(500))).Should().BeNull();
        (await client.WakeAsync(TimeSpan.FromMilliseconds(500))).Should().BeFalse();
        (await client.IsReachableAsync(TimeSpan.FromMilliseconds(500))).Should().BeFalse();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));

        var a = AgentPipe.NameFor(@"C:\Users\x\AppData\Local\Oylik\agent.db");
        AgentPipe.NameFor(@"c:\users\X\appdata\local\oylik\agent.db").Should().Be(a, "yo'l katta-kichik harfdan qat'i nazar");
        AgentPipe.NameFor(@"D:\boshqa\agent.db").Should().NotBe(a, "boshqa OYLIK_HOME — boshqa kanal");
        a.Should().StartWith("Oylik.Agent.").And.HaveLength("Oylik.Agent.".Length + 16);
    }
}
