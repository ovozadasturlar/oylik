using System.Net.Http.Json;
using Oylik.Contracts;
using Oylik.Core.Domain;
using Oylik.Data.Agent;

namespace Oylik.Server.Tests.EndToEnd;

/// <summary>
/// Bosqich 8 uchdan-uchgacha (reja-agent-kopterminal.md §2–3, API v2 §6): bitta agent + UCH soxta terminal (Kirish — faqat kirish,
/// Chiqish — faqat chiqish, Avtomatik) + ikki desktop + telefon, bitta server. Agent xom tanishlarni yuboradi, Keldi/Ketdi qarori
/// serverda (rejim, A10 manbalar orasida — telefon ham); desktoplar voqeani eshik nomi bilan ko'radi (Devices.Name = Terminals.Name);
/// agent qayta ishga tushsa takror yo'q.
/// </summary>
public sealed class MultiTerminalTopologyTests : IAsyncLifetime
{
    private readonly ClientTopology _t = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _t.DisposeAsync();

    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);

    [Fact]
    public async Task One_agent_three_doors_server_decides_and_desktops_see_door_names()
    {
        var desktop1 = await _t.RegisterDesktopAsync();
        var desktop2 = await _t.JoinDesktopAsync(desktop1, "desktop-2");
        var (phone, phoneDevice) = await _t.PairPhoneAsync(desktop1, "Qorovul-1");
        var agent = await _t.AddAgentAsync(desktop1, "agent-1",
            ("DS-IN-0001", "192.0.2.21", "Kirish", TerminalMode.In),
            ("DS-OUT-0002", "192.0.2.22", "Chiqish", TerminalMode.Out),
            ("DS-AUTO-0003", "192.0.2.23", "Avtomatik", TerminalMode.Auto));
        var (entrance, exit, auto) = (agent.Terminals[0], agent.Terminals[1], agent.Terminals[2]);

        // Xodim desktop-1 da → server → uchala terminalga (bitta agent, bitta tick).
        await desktop1.Service.CreatePeriodAsync(new MonthKey(2026, 10));
        var olim = await desktop1.Service.CreateEmployeeAsync("Олим ака", 6_000_000, null, null);
        await desktop1.SyncAsync();
        var tick = await agent.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.TerminalsConnected.Should().Be(3);
        tick.EmployeesWritten.Should().Be(3, "har terminalga");
        foreach (var t in agent.Terminals)
            t.Users.Should().ContainKey(olim.TabelNo.ToString()).WhoseValue.Name.Should().Be("Олим ака");
        entrance.AttendanceMode.Should().Be("disable", "faqat kirish — tugmasiz");
        exit.AttendanceMode.Should().Be("disable");
        auto.AttendanceMode.Should().Be("disable");

        // Server: terminallar nusxasi (nom, rejim) va qurilmalar eshik nomi bilan (DeviceId agentdan).
        var devices = await desktop1.Client.GetDevicesAsync();
        foreach (var (terminal, name) in new[] { (entrance, "Kirish"), (exit, "Chiqish"), (auto, "Avtomatik") })
            devices.Should().Contain(d => d.Id == AgentAttendance.DeviceId(terminal.SerialNo) && d.Name == name, $"{name} eshigi qurilmasi");

        // 08:00 Kirish → Keldi; 08:00:30 yana Kirish → A10 takror (Skipped — yetkazilgan, lekin yozilmagan).
        var day = new DateTimeOffset(2026, 10, 12, 8, 0, 0, Uz);
        _t.Clock.Now = day.AddMinutes(1);
        entrance.Events.Add((1, "1", day));
        entrance.Events.Add((2, "1", day.AddSeconds(30)));
        tick = await agent.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.EventsAdded.Should().Be(2);
        tick.EventsSent.Should().Be(2, "ikkalasi ham serverga yetdi (Accepted + Skipped)");
        var page = await desktop1.Client.GetEventsAsync(0);
        page.Events.Should().ContainSingle("takror yozilmadi").Which.Should().Match<ServerEventDto>(e =>
            e.EmployeeId == olim.Id && e.Type == AttendanceType.In && e.DeviceId == AgentAttendance.DeviceId(entrance.SerialNo));

        // 12:00 Chiqish → Ketdi.
        _t.Clock.Now = day.AddHours(4).AddMinutes(1);
        exit.Events.Add((1, "1", day.AddHours(4)));
        tick = await agent.TickAsync();
        tick.EventsSent.Should().Be(1);
        (await desktop1.Client.GetEventsAsync(0)).Events.Should().HaveCount(2).And.Contain(e => e.Type == AttendanceType.Out && e.DeviceId == AgentAttendance.DeviceId(exit.SerialNo));

        // 13:00 qorovul telefonda Ketdi (tushlikdan chiqdi) → 13:30 Avtomatik terminalda tanish → oxirgi holat Ketdi (telefon) → KELDI.
        var phoneOut = new AttendanceEventDto(Guid.NewGuid(), olim.Id, AttendanceType.Out, day.AddHours(5), null);
        (await phone.PostAsJsonAsync(Api.Routes.Events, new[] { phoneOut }, Api.Json)).EnsureSuccessStatusCode();
        _t.Clock.Now = day.AddHours(5).AddMinutes(31);
        auto.Events.Add((1, "1", day.AddHours(5).AddMinutes(30)));
        tick = await agent.TickAsync();
        tick.EventsSent.Should().Be(1);
        var all = (await desktop1.Client.GetEventsAsync(0)).Events.OrderBy(e => e.OccurredAt).ToList();
        all.Select(e => e.Type).Should().Equal(AttendanceType.In, AttendanceType.Out, AttendanceType.Out, AttendanceType.In);
        all[^1].DeviceId.Should().Be(AgentAttendance.DeviceId(auto.SerialNo), "avtomatik terminal qarori serverda — barcha manbalar bo'yicha");
        all[2].DeviceId.Should().Be(phoneDevice);

        // Ikkala desktop voqealarni eshik nomi bilan ko'radi.
        foreach (var desktop in new[] { desktop1, desktop2 })
        {
            await desktop.SyncAsync();
            var events = desktop.Service.AttendanceEvents.Where(e => e.EmployeeId == olim.Id && !e.IsVoided).OrderBy(e => e.OccurredAt).ToList();
            events.Should().HaveCount(4, desktop.Name);
            events.Select(e => desktop.Service.FindDevice(e.DeviceId)?.Name).Should().Equal("Kirish", "Chiqish", "Qorovul-1", "Avtomatik");
        }

        // Agent qayta ishga tushdi (o'sha agent.db/agent.json): kursorlar saqlangan — takror yo'q, PUT/holat qaytadan, tanish yo'q.
        var restarted = _t.RestartAgent(agent);
        _t.Clock.Advance(TimeSpan.FromSeconds(10));
        tick = await restarted.TickAsync();
        tick.ServerError.Should().BeNull();
        tick.EventsAdded.Should().Be(0);
        tick.EventsSent.Should().Be(0);
        tick.TerminalsConnected.Should().Be(3);
        (await desktop1.Client.GetEventsAsync(0)).Events.Should().HaveCount(4);
        await desktop2.SyncAsync();
        desktop2.Service.AttendanceEvents.Count(e => e.EmployeeId == olim.Id).Should().Be(4);
    }
}
