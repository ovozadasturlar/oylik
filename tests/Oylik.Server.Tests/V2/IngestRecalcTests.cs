using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Data.Sync;
using Xunit;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (2a): telefon/agent voqeasi qabul qilinganda ochiq oyning jadvalli qatorlari PayrollGate ostida qayta hisoblanib saqlanadi va
/// <c>Nudge(Payroll)</c> yuboriladi; GET oy/oylar/vedomost/eksport hech qachon eskirgan emas — hammasi bir xil.
/// </summary>
public sealed class IngestRecalcTests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HubConnection? _hub;
    private HttpClient _admin = null!;
    private HttpClient _desktopKey = null!;
    private string _apiKey = "";
    private Guid _installation;

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    public async Task InitializeAsync()
    {
        _server.Clock.Now = At(14, 10); // dushanba-seshanba smenalaridan keyin; sessiya shu vaqtdan
        var (desktop, id, apiKey, password) = await _server.RegisterV2Async();
        (_desktopKey, _installation, _apiKey) = (desktop, id, apiKey);
        (_admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
    }

    public async Task DisposeAsync()
    {
        if (_hub is not null)
            await _hub.DisposeAsync();
        _server.Dispose();
    }

    private async Task<ChannelReader<SyncNudge>> ListenAsync()
    {
        _hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_server.Server.BaseAddress, Api.Routes.SyncHub), o =>
            {
                o.HttpMessageHandlerFactory = _ => _server.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(_apiKey);
            })
            .AddJsonProtocol(o =>
            {
                foreach (var c in Api.Json.Converters)
                    o.PayloadSerializerOptions.Converters.Add(c);
                o.PayloadSerializerOptions.PropertyNamingPolicy = Api.Json.PropertyNamingPolicy;
            })
            .Build();
        var channel = Channel.CreateUnbounded<SyncNudge>();
        _hub.On<SyncNudge>(SyncHubMethods.Nudge, n => channel.Writer.TryWrite(n));
        await _hub.StartAsync();
        return channel.Reader;
    }

    private static async Task ExpectPayrollNudgeAsync(ChannelReader<SyncNudge> nudges, Guid periodId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var n = await nudges.ReadAsync(cts.Token);
            if (n.Topic == SyncTopic.Payroll && n.Id == periodId)
                return;
        }
    }

    private static async Task<T> Ok<T>(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
    }

    private async Task<long> StoredTotalAsync(Guid employeeId)
    {
        using var scope = _server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ServerDb>().Lines.AsNoTracking()
            .Where(l => l.EmployeeId == employeeId).Select(l => l.Total).SingleAsync();
    }

    /// <summary>Saqlangan qator = GET oy = oylar ro'yxati jami = vedomost = eksport.</summary>
    private async Task<long> AllEqualAsync(Guid periodId, Guid employeeId)
    {
        var line = (await _admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(periodId), Api.Json))!.Lines.Single();
        var summary = (await _admin.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single(p => p.Id == periodId).Summary!;
        var sheet = (await _admin.GetFromJsonAsync<PaySheetDto>(ApiV2.Routes.Sheet(periodId), Api.Json))!.Rows.Single();
        var export = (await _admin.GetFromJsonAsync<ExportDto>(ApiV2.Routes.Periods + $"/{periodId}/export", Api.Json))!.Rows.Single();
        var stored = await StoredTotalAsync(employeeId);

        new[] { summary.TotalSalary, sheet.Total, export.Total, stored }.Should().AllBeEquivalentTo(line.Total,
            "saqlangan qator, oy sahifasi, oylar jami, vedomost va eksport bir xil");
        return line.Total;
    }

    [Fact]
    public async Task Phone_events_recalculate_open_schedule_lines_and_every_read_agrees()
    {
        var period = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var schedule = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var employee = await Ok<EmployeeV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Employees,
            new CreateEmployeeRequest("Sinov Xodim", CalcMode: CalcMode.Schedule, MonthlySalary: 6_000_000), Api.Json));
        (await _admin.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(employee.Id), new AssignScheduleRequest(schedule.Id, new DateOnly(2026, 10, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        (await AllEqualAsync(period.Id, employee.Id)).Should().Be(0, "hali davomat yo'q");

        var nudges = await ListenAsync();
        var (phone, _) = await _server.PairAsync(_desktopKey, _installation);
        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        var events = new List<AttendanceEventDto>();
        foreach (var day in new[] { 12, 13 }) // dushanba, seshanba — ikki to'liq smena
        {
            var inAt = At(day, start.Hour, start.Minute);
            events.Add(new AttendanceEventDto(Guid.NewGuid(), employee.Id, AttendanceType.In, inAt, null));
            events.Add(new AttendanceEventDto(Guid.NewGuid(), employee.Id, AttendanceType.Out, inAt.AddMinutes(schedule.DurationMinutes), null));
        }
        (await phone.PostAsJsonAsync(Api.Routes.Events, events, Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);

        await ExpectPayrollNudgeAsync(nudges, period.Id);
        var twoDays = await AllEqualAsync(period.Id, employee.Id);
        twoDays.Should().BeGreaterThan(0, "ikki to'liq smena — jadvalli qator saqlanganda ham yangilangan");
        var line = (await _admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!.Lines.Single();
        line.WorkedMinutes.Should().Be(2 * (schedule.DurationMinutes - schedule.BreakMinutes));

        // Telefon bitta kunni bekor qildi — qator kamayadi, yana hammasi bir xil
        (await phone.PostAsJsonAsync(Api.Routes.VoidEvent(events[3].Id), new VoidEventRequest("xato"), Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectPayrollNudgeAsync(nudges, period.Id);
        (await AllEqualAsync(period.Id, employee.Id)).Should().BeGreaterThan(0).And.BeLessThan(twoDays);
    }

    private async Task<(PeriodDto Period, EmployeeV2Dto Employee, ScheduleDto Schedule)> ScheduledEmployeeAsync()
    {
        var period = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var schedule = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var employee = await Ok<EmployeeV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Employees,
            new CreateEmployeeRequest("Sinov Xodim", CalcMode: CalcMode.Schedule, MonthlySalary: 6_000_000), Api.Json));
        (await _admin.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(employee.Id), new AssignScheduleRequest(schedule.Id, new DateOnly(2026, 10, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        return (period, employee, schedule);
    }

    [Fact]
    public async Task Agent_terminal_taps_recalculate_open_schedule_lines()
    {
        var (period, employee, schedule) = await ScheduledEmployeeAsync();
        var desktop = new ServerClient("http://localhost", _apiKey, await _server.AdminHttpAsync(_apiKey));
        var code = (await desktop.CreateJoinCodeAsync(_installation, ClientKind.Agent)).Code;
        var joined = await new ServerClient("http://localhost", null, _server.CreateClient()).JoinAsync(_installation, code, "Agent", ClientKind.Agent);
        var agent = _server.CreateClient();
        agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, joined.ApiKey);
        (await agent.PutAsJsonAsync(ApiV2.Routes.Terminals, new List<TerminalConfigDto>
        {
            new("SN-IN", "Kirish", TerminalMode.In, true), new("SN-OUT", "Chiqish", TerminalMode.Out, true),
        }, Api.Json)).EnsureSuccessStatusCode();
        (await agent.PostAsJsonAsync(ApiV2.Routes.TerminalStatus, new List<TerminalStatusV2Dto>
        {
            new("SN-IN", true, At(12, 7), null, 1, 1, 0, Guid.NewGuid()), new("SN-OUT", true, At(12, 7), null, 1, 1, 0, Guid.NewGuid()),
        }, Api.Json)).EnsureSuccessStatusCode();
        var nudges = await ListenAsync();

        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        var inAt = At(12, start.Hour, start.Minute);
        var taps = await Ok<PostTapsResponse>(await agent.PostAsJsonAsync(ApiV2.Routes.TerminalTaps, new List<TapDto>
        {
            new("SN-IN", 1, inAt, employee.TabelNo!, null), new("SN-OUT", 1, inAt.AddMinutes(schedule.DurationMinutes), employee.TabelNo!, null),
        }, Api.Json));
        taps.Accepted.Should().HaveCount(2);

        await ExpectPayrollNudgeAsync(nudges, period.Id);
        (await AllEqualAsync(period.Id, employee.Id)).Should().BeGreaterThan(0, "bitta to'liq smena terminaldan");
    }

    /// <summary>Yangilanishdan oldingi bazada qator eskirgan bo'lishi mumkin — o'qish baribir joriy hisobni beradi (saqlamaydi).</summary>
    [Fact]
    public async Task Reads_recalculate_a_stale_stored_schedule_line()
    {
        var (period, employee, schedule) = await ScheduledEmployeeAsync();
        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        var inAt = At(12, start.Hour, start.Minute);
        await Ok<EventV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(employee.Id, AttendanceType.In, inAt, "qo'lda"), Api.Json));
        await Ok<EventV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(employee.Id, AttendanceType.Out, inAt.AddMinutes(schedule.DurationMinutes), "qo'lda"), Api.Json));
        var fresh = await StoredTotalAsync(employee.Id);
        fresh.Should().BeGreaterThan(0);

        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var line = await db.Lines.SingleAsync(l => l.EmployeeId == employee.Id);
            (line.BasePay, line.OvertimePay, line.WorkedMinutes) = (1, 0, 1); // eski server hisoblagan, yangilanmagan qiymat
            await db.SaveChangesAsync();
        }

        var page = (await _admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!.Lines.Single();
        page.Total.Should().Be(fresh, "o'qishda qayta hisoblanadi");
        (await _admin.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single().Summary!.TotalSalary.Should().Be(fresh);
        (await _admin.GetFromJsonAsync<PaySheetDto>(ApiV2.Routes.Sheet(period.Id), Api.Json))!.Rows.Single().Total.Should().Be(fresh);
        (await _admin.GetFromJsonAsync<ExportDto>(ApiV2.Routes.Periods + $"/{period.Id}/export", Api.Json))!.Rows.Single().Total.Should().Be(fresh);
    }
}
