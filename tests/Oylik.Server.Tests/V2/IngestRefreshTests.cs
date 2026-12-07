using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Server.V2;
using Xunit;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// N3: voqeadan keyingi qayta hisob faqat voqeasi kelgan xodimlarning ochiq oydagi JADVALLI qatorlarini yuklaydi va saqlaydi (natija
/// to'liq yuklash bilan bir xil, boshqa qatorlarga tegilmaydi); kunbay — faqat turtki, ochiq oyda qatori yo'q — hech narsa.
/// N5: commit'dan keyingi qayta hisobdagi har qanday xato logga yoziladi, javob 200.
/// </summary>
public sealed class IngestRefreshTests : IAsyncLifetime
{
    private readonly LinesFault _fault = new();
    private readonly LogCapture _log = new();
    private readonly TestServer _server;
    private HubConnection? _hub;
    private HttpClient _admin = null!;
    private HttpClient _desktopKey = null!;
    private string _apiKey = "";
    private Guid _installation;

    public IngestRefreshTests() => _server = new TestServer
    {
        ExtraServices = s =>
        {
            s.ConfigureDbContext<ServerDb>(o => o.AddInterceptors(_fault));
            s.AddSingleton<ILoggerProvider>(_log);
        },
    };

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 10, day, hour, minute, 0, TimeSpan.FromHours(5));

    public async Task InitializeAsync()
    {
        _server.Clock.Now = At(14, 10);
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

    private static async Task<T> Ok<T>(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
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

    /// <summary>Payroll turtkisi (<paramref name="id"/> bilan) kelguncha o'qiydi; yo'lda kelgan Payroll turtkilari soni (shu bilan).</summary>
    private static async Task<int> PayrollNudgesUntilAsync(ChannelReader<SyncNudge> nudges, Guid? id)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var count = 0;
        while (true)
        {
            var n = await nudges.ReadAsync(cts.Token);
            if (n.Topic != SyncTopic.Payroll)
                continue;
            count++;
            if (n.Id == id)
                return count;
        }
    }

    private async Task<EmployeeV2Dto> EmployeeAsync(string name, Guid? schedule)
    {
        var employee = await Ok<EmployeeV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Employees, schedule is null
            ? new CreateEmployeeRequest(name, DailyRate: 150_000)
            : new CreateEmployeeRequest(name, CalcMode: CalcMode.Schedule, MonthlySalary: 6_000_000), Api.Json));
        if (schedule is { } s)
            (await _admin.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(employee.Id), new AssignScheduleRequest(s, new DateOnly(2026, 10, 1)), Api.Json))
                .EnsureSuccessStatusCode();
        return employee;
    }

    private async Task<(Domain.PayrollLine Line, uint RowVersion)> StoredAsync(Guid employeeId)
    {
        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        var line = await db.Lines.SingleAsync(l => l.EmployeeId == employeeId);
        return (line, (uint)db.Entry(line).Property(ServerDb.RowVersionProperty).CurrentValue!);
    }

    /// <summary>To'liq yuklash (hamma xodim, hamma oy) bilan qayta hisob — saqlanmaydi.</summary>
    private async Task<Domain.PayrollLine> FullRecalculationAsync(Guid employeeId)
    {
        using var scope = _server.Services.CreateScope();
        var ws = scope.ServiceProvider.GetRequiredService<PayrollWorkspace>();
        await ws.LoadAsync(_installation);
        ws.RecalculateOpenSchedules();
        return ws.Periods.Where(p => !p.IsClosed).SelectMany(p => p.Lines).Single(l => l.EmployeeId == employeeId);
    }

    private static void SameSchedule(Domain.PayrollLine stored, Domain.PayrollLine full) =>
        new[] { stored.PlannedMinutes, stored.WorkedMinutes, stored.LateMinutes, stored.EarlyLeaveMinutes, stored.OvertimeMinutes, stored.GraceMinutes }
            .Should().Equal([full.PlannedMinutes, full.WorkedMinutes, full.LateMinutes, full.EarlyLeaveMinutes, full.OvertimeMinutes, full.GraceMinutes]);

    private static void SamePay(Domain.PayrollLine stored, Domain.PayrollLine full)
    {
        SameSchedule(stored, full);
        (stored.BasePay, stored.OvertimePay, stored.OvertimePolicy, stored.OvertimeValue)
            .Should().Be((full.BasePay, full.OvertimePay, full.OvertimePolicy, full.OvertimeValue), "saqlangan = to'liq yuklash bilan hisob");
    }

    [Fact]
    public async Task Only_touched_schedule_lines_are_recalculated_and_match_a_full_load()
    {
        var period = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var schedule = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var touched = await EmployeeAsync("Jadval Bir", schedule.Id);
        var other = await EmployeeAsync("Jadval Ikki", schedule.Id);
        var daily = await EmployeeAsync("Kunbay Uch", null);
        var lineless = await EmployeeAsync("Qatorsiz To'rt", null);
        (await _admin.DeleteAsync(ApiV2.Routes.Line(period.Id, lineless.Id))).EnsureSuccessStatusCode();

        // Boshqa jadvalli xodim qatori eskirgan (masalan, vaqt o'tgan) — avval har voqea uni ham qayta hisoblab saqlardi.
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var line = await db.Lines.SingleAsync(l => l.EmployeeId == other.Id);
            (line.BasePay, line.WorkedMinutes) = (1, 1);
            await db.SaveChangesAsync();
        }
        var otherVersion = (await StoredAsync(other.Id)).RowVersion;

        var nudges = await ListenAsync();
        var (phone, _) = await _server.PairAsync(_desktopKey, _installation);
        async Task PostAsync(params AttendanceEventDto[] events) =>
            (await Ok<PostEventsResponse>(await phone.PostAsJsonAsync(Api.Routes.Events, events.ToList(), Api.Json))).Accepted.Should().HaveCount(events.Length);

        // Ochiq oyda qatori yo'q — turtki yo'q; kunbay — qayta hisob yo'q, faqat turtki (davomat ustunlari, A9).
        await PostAsync(new AttendanceEventDto(Guid.NewGuid(), lineless.Id, AttendanceType.In, At(14, 9), null));
        await PostAsync(new AttendanceEventDto(Guid.NewGuid(), daily.Id, AttendanceType.In, At(13, 9), null),
            new AttendanceEventDto(Guid.NewGuid(), daily.Id, AttendanceType.Out, At(13, 18), null));
        // Tartib (bitta ulanish): qatorsiz — Events; kunbay — Events, Payroll. Ikkinchi Events'gacha Payroll bo'lmasligi kerak.
        var seen = new List<SyncNudge>();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while (!(seen.Count(n => n.Topic == SyncTopic.Events) == 2 && seen[^1] is { Topic: SyncTopic.Payroll } last && last.Id == period.Id))
                seen.Add(await nudges.ReadAsync(cts.Token));
        seen.Where(n => n.Topic is SyncTopic.Events or SyncTopic.Payroll).Select(n => n.Topic)
            .Should().Equal([SyncTopic.Events, SyncTopic.Events, SyncTopic.Payroll], "qatorsiz xodim voqeasi oy sahifasiga turtki bermaydi");
        var page = (await _admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!;
        page.Lines.Single(l => l.EmployeeId == daily.Id).AttendanceDays.Should().Be(1, "kunbay qatorida davomat ustuni (A9 maslahat) voqeadan o'zgaradi — turtki shuning uchun");
        (await StoredAsync(other.Id)).Line.BasePay.Should().Be(1, "kunbay voqeasi jadvalli qatorlarni qayta hisoblamaydi");

        // Jadvalli xodim: faqat uning qatori — to'liq yuklash bilan bir xil; boshqa qatorga tegilmaydi.
        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        var events = new List<AttendanceEventDto>();
        foreach (var day in new[] { 12, 13 })
        {
            var inAt = At(day, start.Hour, start.Minute);
            events.Add(new AttendanceEventDto(Guid.NewGuid(), touched.Id, AttendanceType.In, inAt.AddMinutes(7), null)); // kechikish ham
            events.Add(new AttendanceEventDto(Guid.NewGuid(), touched.Id, AttendanceType.Out, inAt.AddMinutes(schedule.DurationMinutes + 40), null));
        }
        await PostAsync([.. events]);
        await PayrollNudgesUntilAsync(nudges, period.Id);
        var stored = (await StoredAsync(touched.Id)).Line;
        stored.WorkedMinutes.Should().BePositive();
        SamePay(stored, await FullRecalculationAsync(touched.Id));
        var untouched = await StoredAsync(other.Id);
        untouched.Line.BasePay.Should().Be(1, "boshqa xodim qatori yuklanmaydi ham, saqlanmaydi ham");
        untouched.RowVersion.Should().Be(otherVersion, "buxgalter shu qatorni tahrirlayotgan bo'lsa — 409 olmaydi");

        // Bekor qilish ham — faqat o'sha xodim.
        (await phone.PostAsJsonAsync(Api.Routes.VoidEvent(events[3].Id), new VoidEventRequest("xato"), Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        await PayrollNudgesUntilAsync(nudges, period.Id);
        var afterVoid = (await StoredAsync(touched.Id)).Line;
        afterVoid.WorkedMinutes.Should().BeLessThan(stored.WorkedMinutes);
        SamePay(afterVoid, await FullRecalculationAsync(touched.Id));
        (await StoredAsync(other.Id)).RowVersion.Should().Be(otherVersion);

        // O'qish baribir hammasini joriy hisoblaydi.
        page = (await _admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(period.Id), Api.Json))!;
        page.Lines.Single(l => l.EmployeeId == other.Id).Total.Should().Be((await FullRecalculationAsync(other.Id)).Total);
    }

    /// <summary>
    /// Tor yuklash: faqat ochiq oylar, faqat so'ralgan xodimlarning jadvalli qatorlari va voqealari; tor ish maydoni SaveAsync'ga
    /// yaroqsiz (Staff to'liq emas — snapshot sinxroni boshqalarni «o'chirilgan» deb belgilardi).
    /// </summary>
    [Fact]
    public async Task Narrow_load_holds_only_open_periods_and_the_requested_employees()
    {
        var schedule = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var september = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 9), Api.Json));
        var touched = await EmployeeAsync("Jadval Bir", schedule.Id);
        var other = await EmployeeAsync("Jadval Ikki", schedule.Id);
        (await _admin.PostAsJsonAsync(ApiV2.Routes.ClosePeriod(september.Id), new ClosePeriodRequest(Force: true), Api.Json)).EnsureSuccessStatusCode();
        var october = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            foreach (var (employee, day) in new[] { (touched.Id, 12), (other.Id, 12), (touched.Id, 13) })
                db.Events.Add(new AttendanceEvent
                {
                    Seq = 100 + day + (employee == touched.Id ? 0 : 50), Id = Guid.NewGuid(), InstallationId = _installation, EmployeeId = employee,
                    Type = AttendanceType.In, OccurredAt = At(day, 9), ReceivedAt = At(day, 9),
                });
            await db.SaveChangesAsync();
        }

        using var load = _server.Services.CreateScope();
        var ws = load.ServiceProvider.GetRequiredService<PayrollWorkspace>();
        await ws.LoadForIngestAsync(_installation, [touched.Id]);
        ws.Periods.Select(p => p.Id).Should().Equal([october.Id], "yopiq oy yuklanmaydi");
        ws.Periods.Single().Lines.Select(l => l.EmployeeId).Should().Equal([touched.Id]);
        ws.Staff.Select(e => e.Id).Should().Equal([touched.Id]);
        ws.Events.Select(e => e.EmployeeId).Should().HaveCount(2).And.AllBeEquivalentTo(touched.Id);
        await FluentActions.Awaiting(() => ws.SaveAsync([], null!)).Should().ThrowAsync<InvalidOperationException>();

        await ws.LoadAsync(_installation); // to'liq yuklash — tor holat qolmaydi
        ws.Events.Should().HaveCount(3);
        ws.Periods.Should().HaveCount(2);
    }

    public static TheoryData<string, int> Faults => new()
    {
        { "timeout", 1 }, { "npgsql", 1 }, { "domain", 1 }, // xodim qatorlarini aniqlashda (oy noma'lum — Id'siz turtki)
        { "timeout", 2 }, { "domain", 2 },                  // tor yuklashda (PayrollGate ostida — oy ma'lum)
    };

    private static Exception Make(string kind) => kind switch
    {
        "timeout" => new TimeoutException("sinov: baza javob bermadi"),
        "npgsql" => new Npgsql.NpgsqlException("sinov: ulanish uzildi"),
        _ => new Domain.DomainException(Domain.DomainError.PeriodClosed, "sinov: Core xatosi"),
    };

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task Any_refresh_error_after_commit_is_logged_and_the_phone_gets_200(string kind, int failAt)
    {
        var period = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));
        var schedule = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var employee = await EmployeeAsync("Jadval Bir", schedule.Id);
        var nudges = await ListenAsync();
        var (phone, _) = await _server.PairAsync(_desktopKey, _installation);
        var expectedNudge = failAt == 1 ? (Guid?)null : period.Id;

        var first = new AttendanceEventDto(Guid.NewGuid(), employee.Id, AttendanceType.In, At(13, 9), null);
        _fault.Arm(failAt, () => Make(kind));
        var posted = await Ok<PostEventsResponse>(await phone.PostAsJsonAsync(Api.Routes.Events, new List<AttendanceEventDto> { first }, Api.Json));
        posted.Accepted.Should().Equal([first.Id], "voqea commit qilingan — telefon backoff'ga tushmasin");
        _fault.Fired.Should().BeTrue();
        await PayrollNudgesUntilAsync(nudges, expectedNudge);
        _log.Errors("Oylik.Payroll").Should().ContainSingle().Which.Should().BeOfType(Make(kind).GetType());

        _fault.Arm(failAt, () => Make(kind));
        (await phone.PostAsJsonAsync(Api.Routes.VoidEvent(first.Id), new VoidEventRequest("xato"), Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        _fault.Fired.Should().BeTrue();
        await PayrollNudgesUntilAsync(nudges, expectedNudge);
        _log.Errors("Oylik.Payroll").Should().HaveCount(2);

        // Keyingi voqea — odatdagidek qayta hisoblanadi; ish maydoni/ulanish buzilmagan.
        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        var inAt = At(12, start.Hour, start.Minute);
        await Ok<PostEventsResponse>(await phone.PostAsJsonAsync(Api.Routes.Events, new List<AttendanceEventDto>
        {
            new(Guid.NewGuid(), employee.Id, AttendanceType.In, inAt, null),
            new(Guid.NewGuid(), employee.Id, AttendanceType.Out, inAt.AddMinutes(schedule.DurationMinutes), null),
        }, Api.Json));
        await PayrollNudgesUntilAsync(nudges, period.Id);
        var stored = (await StoredAsync(employee.Id)).Line;
        stored.WorkedMinutes.Should().BePositive();
        SamePay(stored, await FullRecalculationAsync(employee.Id));
        using var scope = _server.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ServerDb>().Events.CountAsync(e => e.InstallationId == _installation)).Should().Be(3);
    }

    /// <summary>Qurollantirilgandan keyin «Lines» jadvaliga tegadigan <c>FailAt</c>-inchi buyruqda xato (bir marta).</summary>
    private sealed class LinesFault : DbCommandInterceptor
    {
        private Func<Exception>? _make;
        private int _failAt;
        private int _seen;

        public bool Fired { get; private set; }

        public void Arm(int failAt, Func<Exception> make) => (_failAt, _seen, _make, Fired) = (failAt, 0, make, false);

        private void Check(DbCommand command)
        {
            if (_make is not { } make || !command.CommandText.Contains("\"Lines\"", StringComparison.Ordinal) || Interlocked.Increment(ref _seen) != _failAt)
                return;
            (_make, Fired) = (null, true);
            throw make();
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Check(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, LogLevel Level, Exception? Error)> _entries = new();

        public List<Exception> Errors(string category) =>
            _entries.Where(e => e.Category == category && e.Level >= LogLevel.Error && e.Error is not null).Select(e => e.Error!).ToList();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner._entries.Enqueue((category, logLevel, exception));
        }
    }
}
