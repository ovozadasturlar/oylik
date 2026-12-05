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
