using System.Diagnostics;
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
using Xunit.Abstractions;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.Tests.V2;

/// <summary>Vaqt o'lchovlari boshqa test klasslari bilan parallel yurmaydi (CPU raqobati raqamni buzadi) — parallel to'plamdan keyin, yolg'iz.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LoadMeasurementCollection
{
    public const string Name = "Yuk o'lchovi";
}

/// <summary>Og'ir o'lchov (minglab so'rov, daqiqalar) — faqat <c>OYLIK_TEST_LOAD=1</c> bilan; oddiy to'plamda o'tkazib yuboriladi.</summary>
public sealed class LoadFactAttribute : FactAttribute
{
    public const string Variable = "OYLIK_TEST_LOAD";

    public LoadFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
            Skip = $"{Variable}=1 berilmagan — og'ir o'lchov o'tkazib yuborildi";
    }
}

/// <summary>
/// N3 o'lchovi: smena boshidagi voqealar oqimi (bir nechta telefon parallel, har tanish — alohida POST) paytida voqeadan keyingi
/// qayta hisob vaqti, telefon javobi va buxgalter PATCH kutishi. Ma'lumot sintetik (o'ylab topilgan ismlar); tarix — yopiq oylar
/// (qatorlar + avanslar), ochiq oyda o'tgan kunlar davomati. Oqimdan keyin saqlangan jadvalli qatorlar = to'liq yuklash bilan hisob.
/// Chegaralar — bo'sh mashinadagi o'lchovdan bir necha baravar keng (yuklangan mashinada qayta hisob 53–82 ms ko'rildi). Eski xatti-harakatga (to'liq LoadAsync) qaytishni aniq ushlaydigan test —
/// <see cref="IngestRefreshTests"/> (tor yuklash: faqat ochiq oy va so'ralgan xodimlar).
/// O'lchov (SQLite, pooling'siz, bo'sh mashina; avval → keyin): 22 xodim/1 yil — qayta hisob 41.4 → 20.5 ms, telefon POST mediana
/// 212 → 67 ms; 60 xodim, 20 × 50 — qayta hisob 89.0 → 22.8 ms, oqim 101 → 60 s, POST p95 3077 → 1995 ms, oqimdagi PATCH mediana
/// 1704 → 364 ms, eng uzuni 3292 → 1882 ms.
/// </summary>
public abstract class IngestRefreshLoadScenarios(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private TestServer _server = null!;
    private HttpClient _admin = null!;
    private HttpClient _desktopKey = null!;
    private Guid _installation;
    private long _seq = 1_000_000;

    /// <summary>Xodimlar (oxirgi <paramref name="Daily"/> tasi kunbay), yopiq oylar, telefonlar × har biridan voqea.</summary>
    protected sealed record Shape(string Name, int Employees, int Daily, int ClosedMonths, int Phones, int EventsPerPhone);

    /// <summary>Yuqori chegaralar (ms): bitta qayta hisob (mediana), oqimdagi telefon POST p95, oqimdagi PATCH eng uzuni.</summary>
    protected sealed record Limits(double RefreshMedian, double PostP95, double PatchMax);

    private static DateTimeOffset At(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, Uz);

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        if (CreateServer() is not { } server)
            return;
        _server = server;
        _server.Clock.Now = At(10, 14, 23, 30); // chorshanba kechasi — bugungi kun voqealari o'tmishda
        var (desktop, id, apiKey, password) = await _server.RegisterV2Async();
        (_desktopKey, _installation) = (desktop, id);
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

    /// <summary>Bitta qayta hisob (o'z scope'ida) — xuddi telefon POST'idan keyingidek.</summary>
    private static Task RefreshOnceAsync(IServiceProvider services, Guid installationId, Guid employeeId) =>
        PayrollWorkspace.RefreshAfterIngestAsync(services, installationId, [employeeId]);

    private static double Percentile(List<double> values, double p)
    {
        var sorted = values.Order().ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    private static string Ms(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

    private AttendanceEvent Event(Guid employeeId, AttendanceType type, DateTimeOffset at) => new()
    {
        Seq = ++_seq, Id = Guid.NewGuid(), InstallationId = _installation, EmployeeId = employeeId, Type = type, OccurredAt = at, ReceivedAt = at,
    };

    protected async Task Shift_start_storm(Shape shape, Limits limits)
    {
        // ---------- Ma'lumot ----------
        var schedule = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly);
        var start = TimeOnly.Parse(schedule.Start, CultureInfo.InvariantCulture);
        var first = new Domain.MonthKey(2026, 10);
        for (var i = 0; i < shape.ClosedMonths; i++)
            first = first.Previous();
        var employees = new List<(Guid Id, bool Schedule)>();
        for (var i = 0; i < shape.Employees; i++)
        {
            var scheduled = i < shape.Employees - shape.Daily;
            var e = await Ok<EmployeeV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Employees, scheduled
                ? new CreateEmployeeRequest($"Sinov Xodim {i + 1:00}", CalcMode: CalcMode.Schedule, MonthlySalary: 6_000_000 + i * 10_000)
                : new CreateEmployeeRequest($"Sinov Xodim {i + 1:00}", DailyRate: 150_000), Api.Json));
            if (scheduled)
                (await _admin.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(e.Id), new AssignScheduleRequest(schedule.Id, first.FirstDay), Api.Json))
                    .EnsureSuccessStatusCode();
            employees.Add((e.Id, scheduled));
        }

        // Yopiq oylar: API bilan ochiladi (qatorlar), bazada yopiladi va har qatorga ikki avans (tarix og'irligi).
        for (var key = first; key != new Domain.MonthKey(2026, 10); key = key.Next())
        {
            var period = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(key.Year, key.Month), Api.Json));
            using var scope = _server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            var p = await db.Periods.Include(x => x.Lines).SingleAsync(x => x.Id == period.Id);
            foreach (var line in p.Lines)
                foreach (var amount in new long[] { 300_000, 500_000 })
                {
                    var advance = new Domain.Advance { PayrollLineId = line.Id, Date = key.FirstDay.AddDays(14), Amount = amount, CreatedAt = At(10, 1, 9) };
                    db.Advances.Add(advance);
                    db.Entry(advance).Property(ServerDb.InstallationColumn).CurrentValue = _installation;
                }
            (p.Status, p.ClosedAt) = (Domain.PeriodStatus.Closed, At(10, 1, 9));
            await db.SaveChangesAsync();
        }
        var october = await Ok<PeriodDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10), Api.Json));

        // Ochiq oyning o'tgan ish kunlari davomati (1–13 oktabr, du–ju).
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            for (var day = 1; day <= 13; day++)
            {
                if (At(10, day, 0).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                    continue;
                foreach (var (id, scheduled) in employees)
                {
                    var inAt = scheduled ? At(10, day, start.Hour, start.Minute) : At(10, day, 9);
                    db.Events.Add(Event(id, AttendanceType.In, inAt));
                    db.Events.Add(Event(id, AttendanceType.Out, inAt.AddMinutes(scheduled ? schedule.DurationMinutes : 540)));
                }
            }
            await db.SaveChangesAsync();
        }

        var daily = employees.Last(e => !e.Schedule).Id;
        var rowVersion = (await _admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(october.Id), Api.Json))!
            .Lines.Single(l => l.EmployeeId == daily).RowVersion;
        var patches = 0;
        async Task<double> PatchAsync()
        {
            var sw = Stopwatch.StartNew();
            var res = await Ok<LineUpdateResponse>(await _admin.PatchAsJsonAsync(ApiV2.Routes.Line(october.Id, daily),
                new UpdateLineRequest(Note: $"izoh {++patches}", RowVersion: rowVersion), Api.Json));
            rowVersion = res.Line.RowVersion;
            return sw.Elapsed.TotalMilliseconds;
        }
        await PatchAsync(); // isitish + saqlangan qatorlar joriy holatga (to'g'ridan yozilgan davomat)

        // ---------- Bitta qayta hisob (bo'sh server) ----------
        var target = employees.First(e => e.Schedule).Id;
        var refresh = new List<double>();
        for (var i = 0; i < 15; i++)
        {
            using var scope = _server.Services.CreateScope();
            var sw = Stopwatch.StartNew();
            await RefreshOnceAsync(scope.ServiceProvider, _installation, target);
            refresh.Add(sw.Elapsed.TotalMilliseconds);
        }
        var idlePatch = new List<double>();
        for (var i = 0; i < 5; i++)
            idlePatch.Add(await PatchAsync());

        // ---------- Oqim: telefonlar parallel, har voqea alohida POST; shu paytda buxgalter ketma-ket PATCH ----------
        var phones = new List<HttpClient>();
        for (var i = 0; i < shape.Phones; i++)
            phones.Add((await _server.PairAsync(_desktopKey, _installation, $"Qorovul-{i + 1}")).Phone);
        var plan = new List<AttendanceEventDto>[shape.Phones];
        for (var p = 0; p < shape.Phones; p++)
            plan[p] = [];
        var total = shape.Phones * shape.EventsPerPhone;
        var step = Math.Min(540, 720 / ((total + shape.Employees - 1) / shape.Employees)); // kun 07:00…19:00 oralig'ida
        for (var n = 0; n < total; n++)
        {
            var (id, _) = employees[n % shape.Employees];
            var round = n / shape.Employees; // xodimning shu kungi nechanchi voqeasi: juft — keldi, toq — ketdi
            var at = At(10, 14, 7).AddMinutes(round * step + n % shape.Employees % 30);
            plan[n % shape.Phones].Add(new AttendanceEventDto(Guid.NewGuid(), id, round % 2 == 0 ? AttendanceType.In : AttendanceType.Out, at, null));
        }

        var posts = new List<double>();
        var stormPatches = new List<double>();
        var storm = Stopwatch.StartNew();
        var phoneTasks = Enumerable.Range(0, shape.Phones).Select(p => Task.Run(async () =>
        {
            var mine = new List<double>();
            foreach (var e in plan[p])
            {
                var sw = Stopwatch.StartNew();
                var res = await phones[p].PostAsJsonAsync(Api.Routes.Events, new List<AttendanceEventDto> { e }, Api.Json);
                mine.Add(sw.Elapsed.TotalMilliseconds);
                res.StatusCode.Should().Be(HttpStatusCode.OK);
            }
            return mine;
        })).ToList();
        var all = Task.WhenAll(phoneTasks);
        do
        {
            stormPatches.Add(await PatchAsync()); // buxgalter: taxminan har yarim soniyada bitta katak
            await Task.WhenAny(all, Task.Delay(500));
        }
        while (!all.IsCompleted);
        foreach (var mine in await all)
            posts.AddRange(mine);
        var stormMs = storm.Elapsed.TotalMilliseconds;

        // ---------- Natija: saqlangan jadvalli qatorlar = to'liq yuklash bilan hisob ----------
        using (var scope = _server.Services.CreateScope())
        {
            var ws = scope.ServiceProvider.GetRequiredService<PayrollWorkspace>();
            await ws.LoadAsync(_installation);
            ws.RecalculateOpenSchedules();
            var full = ws.FindPeriod(october.Id)!.Lines.Where(l => l.IsSchedule)
                .ToDictionary(l => l.EmployeeId, l => (l.WorkedMinutes, l.LateMinutes, l.OvertimeMinutes, l.BasePay, l.OvertimePay));
            using var read = _server.Services.CreateScope();
            var stored = (await read.ServiceProvider.GetRequiredService<ServerDb>().Lines.AsNoTracking()
                    .Where(l => l.PeriodId == october.Id && l.PayMode == Domain.PayMode.Schedule).ToListAsync())
                .ToDictionary(l => l.EmployeeId, l => (l.WorkedMinutes, l.LateMinutes, l.OvertimeMinutes, l.BasePay, l.OvertimePay));
            stored.Should().BeEquivalentTo(full, "oqimdan keyin saqlangan qatorlar to'liq yuklash bilan bir xil");
            full.Values.Should().Contain(v => v.WorkedMinutes > 0);
        }

        var report = string.Join(Environment.NewLine,
            $"N3 o'lchov [{shape.Name}] — {shape.Employees} xodim ({shape.Daily} kunbay), {shape.ClosedMonths} yopiq + 1 ochiq oy, " +
            $"{shape.Phones} telefon × {shape.EventsPerPhone} voqea ({total} POST)",
            $"  qayta hisob (bo'sh): mediana {Ms(Percentile(refresh, 0.5))} ms, eng uzuni {Ms(refresh.Max())} ms",
            $"  PATCH (bo'sh): mediana {Ms(Percentile(idlePatch, 0.5))} ms",
            $"  oqim: {Ms(stormMs)} ms; telefon POST mediana {Ms(Percentile(posts, 0.5))} / p95 {Ms(Percentile(posts, 0.95))} / eng uzuni {Ms(posts.Max())} ms",
            $"  oqim paytida PATCH ({stormPatches.Count} ta): mediana {Ms(Percentile(stormPatches, 0.5))} / eng uzuni {Ms(stormPatches.Max())} ms");
        output.WriteLine(report);
        Console.WriteLine(report);

        Percentile(refresh, 0.5).Should().BeLessThan(limits.RefreshMedian, report);
        Percentile(posts, 0.95).Should().BeLessThan(limits.PostP95, report);
        stormPatches.Max().Should().BeLessThan(limits.PatchMax, report);
    }
}

[Collection(LoadMeasurementCollection.Name)]
public sealed class IngestRefreshLoadTests(ITestOutputHelper output) : IngestRefreshLoadScenarios(output)
{
    protected override TestServer CreateServer() => new() { Settings = new Dictionary<string, string> { ["Oylik:PairPermitsPerMinute"] = "1000" } };

    /// <summary>Og'ir holat (faqat <c>OYLIK_TEST_LOAD=1</c>): 60 xodim, 2 yopiq + 1 ochiq oy, 20 telefon × 50 voqea.</summary>
    [LoadFact]
    public Task Sixty_employees_twenty_phones() =>
        Shift_start_storm(new Shape("60 xodim", 60, 6, 2, 20, 50), new Limits(RefreshMedian: 150, PostP95: 6_000, PatchMax: 6_000));

    /// <summary>Mijoz o'lchamida: 22 xodim, bir yillik tarix (11 yopiq + 1 ochiq oy), 2 telefon — har xodim keldi + ketdi.</summary>
    [Fact]
    public Task Client_size_twenty_two_employees_a_year_of_history() =>
        Shift_start_storm(new Shape("22 xodim, 1 yil", 22, 2, 11, 2, 22), new Limits(RefreshMedian: 150, PostP95: 2_000, PatchMax: 1_500));
}

/// <summary>Xuddi shu o'lchov PostgreSQL'da — faqat <c>OYLIK_TEST_PG</c> bilan (raqamlar hisobot uchun).</summary>
[Collection(LoadMeasurementCollection.Name)]
public sealed class IngestRefreshLoadPostgresTests(ITestOutputHelper output) : IngestRefreshLoadScenarios(output)
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer() => string.IsNullOrWhiteSpace(Admin)
        ? null
        : new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString)
        {
            Settings = new Dictionary<string, string> { ["Oylik:PairPermitsPerMinute"] = "1000" },
        };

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

    [PostgresFact]
    public Task Sixty_employees_twenty_phones() =>
        Shift_start_storm(new Shape("60 xodim, PG", 60, 6, 2, 20, 50), new Limits(RefreshMedian: 150, PostP95: 6_000, PatchMax: 6_000));

    [PostgresFact]
    public Task Client_size_twenty_two_employees_a_year_of_history() =>
        Shift_start_storm(new Shape("22 xodim, 1 yil, PG", 22, 2, 11, 2, 22), new Limits(RefreshMedian: 150, PostP95: 2_000, PatchMax: 1_500));
}
