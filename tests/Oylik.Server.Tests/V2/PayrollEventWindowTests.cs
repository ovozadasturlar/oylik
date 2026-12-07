using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Server.V2;
using Xunit;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// #10: PayrollWorkspace davomatni faqat so'ralgan oylar uchun yuklaydi (mahalliy oy chegarasi ± 2 kun) — eski ochiq oy bugungacha
/// hamma voqeani tortmaydi; hisob natijasi barcha voqealar bilan qilingan hisob bilan bir xil.
/// </summary>
public abstract class PayrollEventWindowScenarios : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private Guid _installation;
    private long _seq = 1_000_000;

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute = 0) => new(year, month, day, hour, minute, 0, Uz);

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        if (CreateServer() is not { } server)
            return;
        _server = server;
        _server.Clock.Now = At(2026, 12, 14, 10);
        var (_, id, apiKey, password) = await _server.RegisterV2Async();
        _installation = id;
        (_admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
    }

    public async Task DisposeAsync()
    {
        _server?.Dispose();
        await CleanupAsync();
    }

    private static async Task<T> Ok<T>(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
    }

    private AttendanceEvent Event(Guid employeeId, AttendanceType type, DateTimeOffset at) => new()
    {
        Seq = ++_seq, Id = Guid.NewGuid(), InstallationId = _installation, EmployeeId = employeeId, Type = type, OccurredAt = at, ReceivedAt = at,
    };

    protected async Task Old_open_month_loads_only_its_own_window_and_totals_match_a_full_load()
    {
        var schedule = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var employee = await Ok<EmployeeV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Employees,
            new CreateEmployeeRequest("Sinov Xodim", CalcMode: CalcMode.Schedule, MonthlySalary: 6_000_000), Api.Json));
        (await _admin.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(employee.Id), new AssignScheduleRequest(schedule.Id, new DateOnly(2026, 1, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        // Ochiq oy bittagina (R) — eski yanvar ochiq qolgan, bugun dekabr: avval oyna yanvar…dekabr (hammasi) edi.
        var january = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 1), Api.Json));

        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        List<AttendanceEvent> Shift(int year, int month, int day)
        {
            var inAt = At(year, month, day, start.Hour, start.Minute);
            return [Event(employee.Id, AttendanceType.In, inAt), Event(employee.Id, AttendanceType.Out, inAt.AddMinutes(schedule.DurationMinutes))];
        }

        // Yanvar oynasi (mahalliy 2025-12-30 00:00 … 2026-02-03 00:00): smenalar, oy chegarasidagi tungi juftlik, chekkalar.
        var januaryWindow = new List<AttendanceEvent>
        {
            Event(employee.Id, AttendanceType.Out, At(2025, 12, 30, 2)),    // mahalliy chegara ichida (UTC bo'yicha 29-dekabr)
            Event(employee.Id, AttendanceType.In, At(2026, 1, 31, 22)),     // tungi smena: Out keyingi oyda
            Event(employee.Id, AttendanceType.Out, At(2026, 2, 1, 7)),
            Event(employee.Id, AttendanceType.In, At(2026, 2, 2, 9)),       // zaxirada, Out'siz
        };
        foreach (var day in new[] { 5, 6, 7, 8, 9, 26, 27, 28, 29, 30 })
            januaryWindow.AddRange(Shift(2026, 1, day));
        var outside = new List<AttendanceEvent> { Event(employee.Id, AttendanceType.In, At(2026, 2, 3, 1)) }; // zaxiradan keyin (mahalliy)
        var march = Shift(2026, 3, 10);
        var otherMonths = Shift(2026, 6, 8).Concat(Shift(2026, 6, 9)).Concat(Shift(2026, 10, 12))
            .Append(Event(employee.Id, AttendanceType.In, At(2026, 6, 30, 23))).Append(Event(employee.Id, AttendanceType.Out, At(2026, 7, 1, 6))).ToList();
        var december = new[] { 7, 8, 9, 10, 11 }.SelectMany(d => Shift(2026, 12, d)).ToList();
        december.Add(Event(employee.Id, AttendanceType.In, At(2026, 12, 14, start.Hour, start.Minute))); // bugun — ichkarida
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            db.Events.AddRange(januaryWindow.Concat(outside).Concat(march).Concat(otherMonths).Concat(december));
            await db.SaveChangesAsync();
        }

        using (var scope = _server.Services.CreateScope())
        {
            var ws = scope.ServiceProvider.GetRequiredService<PayrollWorkspace>();
            await ws.LoadAsync(_installation); // ochiq oy (yanvar) + joriy oy (dekabr — bugungi holat uchun)
            ws.Periods.Should().ContainSingle();

            var expected = januaryWindow.Concat(december).Select(e => e.Id).ToList();
            ws.Events.Select(e => e.Id).Should().BeEquivalentTo(expected, "faqat ochiq oylar oynasi — fevral 3 … noyabr oralig'i yuklanmaydi");

            await ws.EnsureEventsAsync([new Domain.MonthKey(2026, 1), new Domain.MonthKey(2026, 12)]);
            ws.Events.Select(e => e.Id).Should().BeEquivalentTo(expected, "yuklangan oyna qayta so'ralmaydi, takror yo'q");

            await ws.EnsureEventsAsync([new Domain.MonthKey(2026, 3)]);
            ws.Events.Select(e => e.Id).Should().BeEquivalentTo(expected.Concat(march.Select(e => e.Id)), "mart qo'shildi, iyun/oktyabr hali yo'q");

            // Natija = barcha voqealar bilan (avvalgi «oyna faqat kengayadi» ustto'plami) qilingan hisob.
            var all = (await ws.Db.Events.AsNoTracking().Where(e => e.InstallationId == _installation).ToListAsync()).Select(PayrollWorkspace.ToDomain).ToList();
            all.Should().HaveCount(januaryWindow.Count + outside.Count + march.Count + otherMonths.Count + december.Count);
            var reference = Domain.AttendanceRules.AnalyzeAll(all, ws.Zone, ws.Now, id => Domain.AttendanceRules.ScheduleMaxPair(ws.ContextFor(id)));
            foreach (var period in ws.Periods)
            {
                var line = period.Lines.Single();
                var full = Domain.ScheduleCalculator.Calculate(period.Key, line.MonthlySalary, reference[line.EmployeeId].Pairs,
                    ws.ContextFor(line.EmployeeId), ws.PolicyFor(ws.EmployeeOf(line)));
                var windowed = ws.CalculateSchedule(period, line);
                windowed.Should().BeEquivalentTo(full, $"{period.Key} hisobi oyna bilan ham, hamma voqea bilan ham bir xil");
                windowed.WorkedMinutes.Should().BePositive();

                var first = period.Key.FirstDay.ToDateTime(TimeOnly.MinValue);
                var from = new DateTimeOffset(first, ws.Zone.GetUtcOffset(first));
                var to = from.AddDays(DateTime.DaysInMonth(period.Key.Year, period.Key.Month));
                ws.UnconfirmedEventsCount(period).Should().Be(reference[line.EmployeeId].Issues.Count(i => i.Event.OccurredAt >= from && i.Event.OccurredAt < to));
            }
            var januaryWorked = ws.CalculateSchedule(ws.FindPeriod(january.Id)!, ws.FindPeriod(january.Id)!.Lines.Single()).WorkedMinutes;

            // API orqali ham (o'z ish maydoni: LoadAsync + EnsureEventsAsync([yanvar])) — o'sha natija.
            var page = await _admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(january.Id), Api.Json);
            page!.Lines.Single().WorkedMinutes.Should().Be(januaryWorked);
        }
    }
}

public sealed class PayrollEventWindowTests : PayrollEventWindowScenarios
{
    protected override TestServer CreateServer() => new();

    [Fact] public Task Old_open_month_loads_only_its_own_window_and_totals_match_a_full_load_() => Old_open_month_loads_only_its_own_window_and_totals_match_a_full_load();
}

/// <summary>Xuddi shu ssenariy PostgreSQL'da (timestamptz chegaralari UTC bo'lishi shart) — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class PayrollEventWindowPostgresTests : PayrollEventWindowScenarios
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer() => string.IsNullOrWhiteSpace(Admin)
        ? null
        : new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString);

    protected override async Task CleanupAsync()
    {
        if (string.IsNullOrWhiteSpace(Admin))
            return;
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact] public Task Old_open_month_loads_only_its_own_window_and_totals_match_a_full_load_() => Old_open_month_loads_only_its_own_window_and_totals_match_a_full_load();
}
