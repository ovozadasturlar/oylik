using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Legacy;
using Oylik.Legacy.Export;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// R2 (PG17 mashqi; M1/M2/M4 — oylik tekshiruvidan): <c>admin period-diff</c> — import qilingan oyning HOZIRGI qatorlari (GET period bilan bir xil) eksport fayli bilan:
/// ochiq oyga voqea qo'shilsa faqat o'sha jadvalli tabel chiqadi (kod 0), ism chiqmaydi; kunbay qator o'zgarsa yoki qator yo'qolsa —
/// kod 3; texnik rejimda ham ishlaydi; argument/fayl xatolari.
/// </summary>
public abstract class PeriodDiffScenarios : IAsyncLifetime
{
    protected TestServer Server = null!;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-period-diff-" + Guid.NewGuid().ToString("N"));
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public Task InitializeAsync()
    {
        new AppPaths(_root).EnsureCreated();
        if (CreateServer() is { } server)
            Server = server;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        Server?.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        await CleanupAsync();
    }

    private sealed record World(Guid Installation, HttpClient Admin, Guid Period, Guid Guard, Guid Office, Guid Helper, string File);

    /// <summary>
    /// Eski desktop: oktabr (ochiq — server soati 12-oktabr): tabel 1 jadvalli (sutkalik smena, bitta navbat), tabel 2 kunbay 20 kun,
    /// tabel 3 kunbay bo'sh qator; <paramref name="closeOctober"/> — oktabr yopilgan (noyabr ochiq); <paramref name="legacy"/> — eksportdan oldin
    /// noutbukda qo'shimcha (qorovul, hisobchi). Eksport → import → eksport fayli diskda.
    /// </summary>
    private async Task<World> SeedAsync(bool closeOctober = false, Func<PayrollService, Employee, Employee, Task>? legacy = null)
    {
        var (_, installation, apiKey, password) = await Server.RegisterV2Async();
        var (admin, _) = await Server.LoginV2Async(apiKey, "admin", password);
        var paths = new AppPaths(_root);
        Guid guard, office, helper;
        using (var service = new PayrollService(paths, Server.Clock))
        {
            await service.InitializeAsync(dailyBackup: false);
            await service.SaveSettingsAsync(s => s.InstallationId = installation);
            var g = await service.CreateEmployeeAsync("Sinov Qorovul", 6_400_000, null, null);
            var o = await service.CreateEmployeeAsync("Sinov Hisobchi", 6_000_000, null, null);
            var h = await service.CreateEmployeeAsync("Sinov Yordamchi", 3_000_000, null, null);
            (guard, office, helper) = (g.Id, o.Id, h.Id);
            await service.SetPayModeAsync(g, PayMode.Schedule);
            await service.AssignScheduleAsync(g, service.FindSchedule(WorkSchedule.SampleDailyId), new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 1));
            var oct = await service.CreatePeriodAsync(new MonthKey(2026, 10));
            await service.AddManualEventAsync(g, AttendanceEventType.In, new DateTimeOffset(2026, 10, 1, 8, 10, 0, Uz), "test");
            await service.AddManualEventAsync(g, AttendanceEventType.Out, new DateTimeOffset(2026, 10, 2, 8, 0, 0, Uz), "test");
            await service.SetDaysWorkedAsync(oct, oct.FindLine(o.Id)!, 20);
            if (legacy is not null)
                await legacy(service, g, o);
            if (closeOctober)
                await service.ClosePeriodAsync(oct);
        }
        SqliteConnection.ClearAllPools();
        var export = await LegacyExporter.ExportAsync(paths.Database, Server.Clock);
        var res = await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export.Export, Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var file = Path.Combine(_root, "eksport.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(export.Export, Api.Json));
        var period = (await admin.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Single(p => p.Month == 10).Id;
        return new World(installation, admin, period, guard, office, helper, file);
    }

    private async Task<(int Code, string Output)> CliAsync(params string[] args)
    {
        using var scope = Server.Services.CreateScope();
        var output = new StringWriter();
        var code = await AdminCli.RunAsync(["admin", .. args], scope.ServiceProvider.GetRequiredService<ServerDb>(), Server.Clock, output);
        return (code, output.ToString());
    }

    private Task<(int Code, string Output)> DiffAsync(World w, string? file = null, int month = 10) =>
        CliAsync("period-diff", "--installation", w.Installation.ToString(), "--year", "2026", "--month", month.ToString(CultureInfo.InvariantCulture),
            "--against", file ?? w.File);

    /// <summary>Farqli qatorlar (yaqin juft qatorlari — <see cref="Pairs"/> — kirmaydi).</summary>
    private static List<string> Rows(string output) => Lines(output).Where(l => l.StartsWith("  tabel", StringComparison.Ordinal) && !l.Contains(" ↔ ")).ToList();

    /// <summary>Yaqin juft qatorlari (takror va turi boshqa).</summary>
    private static List<string> Pairs(string output) => Lines(output).Where(l => l.StartsWith("  tabel", StringComparison.Ordinal) && l.Contains(" ↔ ")).ToList();

    private static IEnumerable<string> Lines(string output) => output.Split('\n').Select(l => l.TrimEnd('\r'));

    private static string Money(long value) => value.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', ' ');

    private async Task<PayrollLineDto> LineAsync(World w, Guid employee) =>
        (await w.Admin.GetFromJsonAsync<PayrollPageDto>($"{ApiV2.Routes.Periods}/{w.Period}", Api.Json))!.Lines.Single(l => l.EmployeeId == employee);

    private static DateTimeOffset At(int day, int hour, int minute, int second = 0) => new(2026, 10, day, hour, minute, second, Uz);

    /// <summary>Server qurilmasi: telefon (token xeshi) yoki terminal qatori (<see cref="TerminalDevices.TokenHashOf"/>). Nomi — ataylab ismli.</summary>
    private async Task<Guid> AddDeviceAsync(World w, string name, bool terminal)
    {
        using var scope = Server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        var id = Guid.NewGuid();
        db.Devices.Add(new Device
        {
            Id = id, InstallationId = w.Installation, Name = name, PairedAt = Server.Clock.GetUtcNow(),
            TokenHash = terminal ? TerminalDevices.TokenHashOf(w.Installation, id) : Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Faqat Terminals ro'yxatida (agent holat xabaridagi DeviceId; Devices qatori hali yo'q).</summary>
    private async Task<Guid> AddTerminalOnlyAsync(World w, string name)
    {
        using var scope = Server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        var id = Guid.NewGuid();
        db.Terminals.Add(new Terminal { InstallationId = w.Installation, Serial = "SINOV-" + id.ToString("N")[..8], Name = name, DeviceId = id, UpdatedAt = Server.Clock.GetUtcNow() });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>To'g'ridan bazaga (merge kabi — qator qayta hisoblanmaydi). Qaytaradi: Id'lar.</summary>
    private async Task<List<Guid>> AddEventsAsync(World w, params (Guid Employee, AttendanceType Type, DateTimeOffset At, Guid? Device)[] events)
    {
        using var scope = Server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        var ids = new List<Guid>();
        foreach (var (employee, type, at, device) in events)
        {
            ids.Add(Guid.NewGuid());
            db.Events.Add(new AttendanceEvent
            {
                Id = ids[^1], InstallationId = w.Installation, EmployeeId = employee, Type = type, OccurredAt = at, DeviceId = device,
                ReceivedAt = Server.Clock.GetUtcNow(), Seq = await Endpoints.NextSeqAsync(db),
            });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private Task VoidAsync(params Guid[] ids) => SetVoidedAsync(true, ids);

    private async Task SetVoidedAsync(bool voided, params Guid[] ids)
    {
        using var scope = Server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        foreach (var e in await db.Events.Where(e => ids.Contains(e.Id)).ToListAsync())
            (e.IsVoided, e.VoidedAt, e.VoidReason, e.Seq) = (voided, voided ? Server.Clock.GetUtcNow() : (DateTimeOffset?)null, voided ? "test" : null, await Endpoints.NextSeqAsync(db));
        await db.SaveChangesAsync();
    }

    private async Task<int> StoredMinutesAsync(Guid employee)
    {
        using var scope = Server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        return (await db.Lines.AsNoTracking().SingleAsync(l => l.EmployeeId == employee)).WorkedMinutes;
    }

    private async Task SetDaysAsync(World w, Guid employee, decimal days)
    {
        var line = await LineAsync(w, employee);
        var res = await w.Admin.PatchAsJsonAsync($"{ApiV2.Routes.Periods}/{w.Period}/lines/{employee}", new UpdateLineRequest(DaysWorked: days, RowVersion: line.RowVersion), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    protected async Task Only_changed_rows_are_listed_by_tabel_and_daily_or_missing_rows_stop()
    {
        var w = await SeedAsync();
        var (code, output) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok, output);
        output.Should().Contain("Farq yo'q").And.Contain("fayl 3 qator, server 3 qator").And.Contain("Kunbay qatorda farq: yo'q")
            .And.Contain("Yaqin takror (≤2 daq): 0").And.Contain("Yaqin, turi boshqa (≤2 daq): 0").And.NotContain("TO'XTASH");

        var before = await LineAsync(w, w.Guard);
        before.WorkedMinutes.Should().Be(1430, "faylda — bitta navbat (10 daqiqa kech)");

        // A'dan ko'chgan voqealar (merge kabi — to'g'ridan bazaga, qator qayta hisoblanmaydi): saqlangan qator eskirgan, GET period jonli
        await AddEventsAsync(w, (w.Guard, AttendanceType.In, At(3, 8, 0), null), (w.Guard, AttendanceType.Out, At(4, 8, 0), null));
        var after = await LineAsync(w, w.Guard);
        after.WorkedMinutes.Should().Be(1430 + 1440);
        (await StoredMinutesAsync(w.Guard)).Should().Be(1430, "bazadagi qator eskirgan — period-diff ham GET kabi qayta hisoblashi kerak");
        (code, output) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok, "faqat jadvalli qator — kutilgan farq: " + output);
        Rows(output).Should().ContainSingle().Which.Should().Be(
            $"  tabel 1 · Jadval · fayl {Money(before.Total)} / 1430 daq → server {Money(after.Total)} / 2870 daq · farq +{Money(after.Total - before.Total)}"
            + " · tushuntirish: faylda yo'q 2, bekor holati farqli 0", "M1: farq faylda yo'q ikki voqeadan");
        output.Should().Contain($"Jami farq (server − fayl): +{Money(after.Total - before.Total)} so'm").And.Contain("Kunbay qatorda farq: yo'q")
            .And.NotContain("TO'XTASH").And.NotContain("Sinov", "ism chiqmaydi (server qiymati — GET period bilan bir xil)");
        (await StoredMinutesAsync(w.Guard)).Should().Be(1430, "period-diff faqat o'qiydi");

        // Texnik rejimda ham (faqat o'qiydi)
        using (var scope = Server.Services.CreateScope())
            await MaintenanceMode.SetAsync(scope.ServiceProvider.GetRequiredService<ServerDb>(), true, Server.Clock.GetUtcNow(), "test");
        (code, _) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok);
        using (var scope = Server.Services.CreateScope())
            await MaintenanceMode.SetAsync(scope.ServiceProvider.GetRequiredService<ServerDb>(), false, Server.Clock.GetUtcNow(), "test");

        // Kunbay qator o'zgardi — to'xtash
        await SetDaysAsync(w, w.Office, 21);
        (code, output) = await DiffAsync(w);
        code.Should().Be(PeriodDiff.Stop, output);
        Rows(output).Should().HaveCount(2).And.Contain(r => r.StartsWith("  tabel 2 · Kunbay · fayl 4 000 000 / 20 kun × 200 000 → server 4 200 000 / 21 kun × 200 000 · farq +200 000", StringComparison.Ordinal));
        output.Should().Contain("Kunbay qatorda farq: bor").And.Contain("TO'XTASH").And.NotContain("Sinov");

        // Qaytarildi — yana faqat jadvalli; qator yo'qolsa — to'xtash
        await SetDaysAsync(w, w.Office, 20);
        (code, _) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok);
        (await w.Admin.DeleteAsync($"{ApiV2.Routes.Periods}/{w.Period}/lines/{w.Helper}")).EnsureSuccessStatusCode();
        (code, output) = await DiffAsync(w);
        code.Should().Be(PeriodDiff.Stop, output);
        Rows(output).Should().Contain(r => r.StartsWith("  tabel 3 · Kunbay · fayl 0 / 0 kun × ", StringComparison.Ordinal) && r.Contains("→ serverda yo'q"));
        output.Should().Contain("Faylda bor, serverda yo'q: 1").And.Contain("Kunbay qatorda farq: yo'q");

        // Qator qaytdi; faqat serverda bor kunbay qator (importdan keyin qo'shilgan xodim) — ham to'xtash
        (await w.Admin.PostAsync($"{ApiV2.Routes.Periods}/{w.Period}/lines/{w.Helper}", null)).EnsureSuccessStatusCode();
        (code, _) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok);
        (await w.Admin.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov Yangi", MonthlySalary: 3_000_000), Api.Json)).EnsureSuccessStatusCode();
        (code, output) = await DiffAsync(w);
        code.Should().Be(PeriodDiff.Stop, output);
        Rows(output).Should().HaveCount(2).And.Contain(r => r.StartsWith("  tabel 4 · Kunbay · faylda yo'q → server 0 / 0 kun × 100 000 · farq 0", StringComparison.Ordinal));
        output.Should().Contain("Kunbay qatorda farq: bor").And.NotContain("Faylda bor, serverda yo'q").And.NotContain("Sinov");
    }

    /// <summary>
    /// H1: eski desktopdagi voqea (qo'lda yoki terminaldan o'qilgan) A'dagi tanishidan boshqa Id bilan — B'da bitta kirish ikki marta.
    /// Bir xodim, bir tur, ≤ 2 daqiqa, tirik — hisoblanadi (tabel bo'yicha, ismsiz) va kod 3; bekor qilingani, 3 daqiqalik — yo'q.
    /// </summary>
    protected async Task Near_duplicate_live_events_are_listed_by_tabel_and_stop()
    {
        var w = await SeedAsync();
        var device = Guid.NewGuid();
        var dups = await AddEventsAsync(w,
            (w.Guard, AttendanceType.In, At(1, 8, 11), device), // fayldagi 08:10 kirishi terminaldan ham (boshqa Id, 1 daqiqa)
            (w.Office, AttendanceType.In, At(5, 9, 2), null), // 09:00 dan aynan 2 daqiqa
            (w.Office, AttendanceType.In, At(5, 9, 4), null)); // undan yana 2 daqiqa — ikkinchi juft
        var voided = await AddEventsAsync(w, (w.Guard, AttendanceType.In, At(1, 8, 12), null));
        await VoidAsync([.. voided]);
        await AddEventsAsync(w,
            (w.Office, AttendanceType.In, At(5, 9, 0), null),
            (w.Guard, AttendanceType.Out, At(2, 8, 3), null), // fayldagi 08:00 chiqishidan 3 daqiqa — takror emas
            (w.Office, AttendanceType.Out, At(5, 9, 1), null)); // boshqa tur — takror emas

        var (code, output) = await DiffAsync(w);
        code.Should().Be(PeriodDiff.Stop, output);
        output.Should().Contain("Yaqin takror (≤2 daq): 3 — tabel 1 (1), 2 (2)" + Environment.NewLine)
            .And.Contain("manbasi farqli (qurilma ↔ qo'lda/boshqa qurilma): 1").And.Contain("Kunbay qatorda farq: yo'q")
            .And.Contain("TO'XTASH").And.NotContain("Sinov", "ism chiqmaydi");
        // M4: turi boshqa (toggle terminal) — 09:00 In / 09:01 Out va 09:01 Out / 09:02 In; faqat ma'lumot
        output.Should().Contain("Yaqin, turi boshqa (≤2 daq): 2 — tabel 2 (2)" + Environment.NewLine);
        Pairs(output).Should().HaveCount(5, "har juft alohida qatorda: 3 takror + 2 turi boshqa");

        await VoidAsync([.. dups]);
        (code, output) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok, "bekor qilinganlar hisoblanmaydi, turi boshqa — to'xtatmaydi: " + output);
        output.Should().Contain("Yaqin takror (≤2 daq): 0" + Environment.NewLine).And.NotContain("manbasi farqli")
            .And.Contain("Yaqin, turi boshqa (≤2 daq): 1 — tabel 2 (1)" + Environment.NewLine);
        Pairs(output).Should().ContainSingle().Which.Should().Be("  tabel 2 · 2026-10-05 · Keldi ↔ Ketdi · 09:00:00 (merge, qo'lda) ↔ 09:01:00 (merge, qo'lda)");
    }

    /// <summary>
    /// 0.3.2 (oylik): har yaqin juft alohida qatorda — sana, tur, soniyagacha vaqt, fayl/merge, manba TURI (qurilma nomi va xodim ismi
    /// chiqmaydi) va qaysi nusxa bekor qilinadi: fayl + merge — merge nusxasi (u oldin bo'lsa ham); ikkalasi fayl, ikkalasi merge yoki vaqt
    /// va manba bir xil — istalgan bittasi; 3 ta ketma-ket — ikki qator, har birida o'z belgisi; turi boshqa — belgisiz. Kod o'zgarmagan.
    /// </summary>
    protected async Task Near_pairs_are_listed_one_per_line_with_source_kind_and_the_copy_to_void()
    {
        var laptopTerminal = Guid.NewGuid();
        var w = await SeedAsync(legacy: async (service, _, office) =>
        {
            // Noutbukda: qo'lda va eski desktop o'zi o'qigan terminal (importda «ko'chirilgan terminal» qurilmasi) — ikkalasi faylda
            await service.AddManualEventAsync(office, AttendanceEventType.In, At(5, 9, 0), "test");
            await service.ApplyServerEventsAsync([new Oylik.Core.Domain.AttendanceEvent { EmployeeId = office.Id, Type = AttendanceEventType.In, OccurredAt = At(5, 9, 1, 30), DeviceId = laptopTerminal }], 0);
            await service.AddManualEventAsync(office, AttendanceEventType.Out, At(5, 18, 0), "test");
        });
        var phone = await AddDeviceAsync(w, "Sinov Karimov telefoni", terminal: false);
        var door = await AddDeviceAsync(w, "Sinov Karimov eshigi", terminal: true);
        var bridge = await AddTerminalOnlyAsync(w, "Sinov Karimov kirishi");
        await AddEventsAsync(w,
            (w.Guard, AttendanceType.In, At(1, 8, 11, 40), phone), // fayldagi 08:10:00 (qo'lda) dan keyin
            (w.Guard, AttendanceType.Out, At(2, 7, 59, 5), door), // fayldagi 08:00:00 dan OLDIN — belgi baribir merge nusxasida
            (w.Office, AttendanceType.In, At(5, 9, 2, 10), Guid.NewGuid()), // 3 ta ketma-ket: 09:00:00 · 09:01:30 (fayl) · 09:02:10 (merge, noma'lum)
            (w.Office, AttendanceType.Out, At(5, 18, 0).AddMilliseconds(400), phone), // soniyasi bir xil, manba boshqa
            (w.Helper, AttendanceType.In, At(6, 7, 0), phone),
            (w.Helper, AttendanceType.In, At(6, 7, 0), phone), // vaqt va manba bir xil
            (w.Helper, AttendanceType.Out, At(6, 18, 0), phone),
            (w.Helper, AttendanceType.Out, At(6, 18, 1), null), // ikkalasi merge
            (w.Helper, AttendanceType.In, At(7, 7, 0), null),
            (w.Helper, AttendanceType.Out, At(7, 7, 0, 45), bridge)); // turi boshqa (toggle terminal)

        var (code, output) = await DiffAsync(w);
        code.Should().Be(PeriodDiff.Stop, "kod mantig'i o'zgarmagan — ochiq oyda yaqin takror: " + output);
        output.Should().Contain(string.Join(Environment.NewLine,
            "Yaqin takror (≤2 daq): 7 — tabel 1 (2), 2 (3), 3 (2)",
            "  tabel 1 · 2026-10-01 · Keldi · 08:10:00 (fayl, qo'lda) ↔ 08:11:40 (merge, telefon) → bekor: 08:11:40",
            "  tabel 1 · 2026-10-02 · Ketdi · 07:59:05 (merge, terminal) ↔ 08:00:00 (fayl, qo'lda) → bekor: 07:59:05",
            "  tabel 2 · 2026-10-05 · Keldi · 09:00:00 (fayl, qo'lda) ↔ 09:01:30 (fayl, terminal) → bekor: istalgan bittasi (ikkalasi fayl)",
            "  tabel 2 · 2026-10-05 · Keldi · 09:01:30 (fayl, terminal) ↔ 09:02:10 (merge, qurilma) → bekor: 09:02:10",
            "  tabel 2 · 2026-10-05 · Ketdi · 18:00:00 (fayl, qo'lda) ↔ 18:00:00 (merge, telefon) → bekor: 18:00:00 (telefon)",
            "  tabel 3 · 2026-10-06 · Keldi · 07:00:00 (merge, telefon) ↔ 07:00:00 (merge, telefon) → bekor: istalgan bittasi (vaqt va manba bir xil)",
            "  tabel 3 · 2026-10-06 · Ketdi · 18:00:00 (merge, telefon) ↔ 18:01:00 (merge, qo'lda) → bekor: istalgan bittasi (ikkalasi merge)",
            "  shundan manbasi farqli (qurilma ↔ qo'lda/boshqa qurilma): 6",
            "Yaqin, turi boshqa (≤2 daq): 1 — tabel 3 (1)",
            "  tabel 3 · 2026-10-07 · Keldi ↔ Ketdi · 07:00:00 (merge, qo'lda) ↔ 07:00:45 (merge, terminal)") + Environment.NewLine);
        output.Should().NotContain("Karimov", "qurilma nomi chiqmaydi (telefon nomida ism bo'lishi mumkin)")
            .And.NotContain("Sinov", "xodim ismi chiqmaydi").And.Contain("TO'XTASH");
    }

    /// <summary>
    /// M1: Jadval qatori farqi shu xodimning oydagi voqealari bilan tushuntiriladi. Fayldagi kirish serverda bekor qilingan (bekor holati
    /// farqli) → tushuntirilgan, kod 0; faylda yo'q, lekin bekor qilingan voqea K ga kirmaydi. Voqeasiz farq (jadval sikli surilgan —
    /// sozlama/import) → kod 3.
    /// </summary>
    protected async Task Schedule_row_difference_is_explained_by_events_otherwise_stops()
    {
        var w = await SeedAsync();
        Guid fileIn;
        using (var scope = Server.Services.CreateScope())
            fileIn = await scope.ServiceProvider.GetRequiredService<ServerDb>().Events
                .Where(e => e.EmployeeId == w.Guard && e.Type == AttendanceType.In).Select(e => e.Id).SingleAsync();
        await VoidAsync(fileIn);
        await VoidAsync([.. await AddEventsAsync(w, (w.Guard, AttendanceType.In, At(3, 8, 0), null))]);
        var (code, output) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok, output);
        Rows(output).Should().ContainSingle().Which.Should().StartWith("  tabel 1 · Jadval · fayl ")
            .And.EndWith(" · tushuntirish: faylda yo'q 0, bekor holati farqli 1");
        output.Should().NotContain("Jadval farqi voqeasiz").And.NotContain("TO'XTASH");

        await SetVoidedAsync(false, fileIn);
        (code, output) = await DiffAsync(w);
        (code, output.Contains("Farq yo'q")).Should().Be((AdminCli.Ok, true), output);

        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            (await db.ScheduleAssignments.SingleAsync(a => a.EmployeeId == w.Guard)).CycleAnchor = new DateOnly(2026, 10, 2);
            await db.SaveChangesAsync();
        }
        (code, output) = await DiffAsync(w);
        code.Should().Be(PeriodDiff.Stop, output);
        Rows(output).Should().ContainSingle().Which.Should().StartWith("  tabel 1 · Jadval · fayl ")
            .And.EndWith(" · tushuntirish: faylda yo'q 0, bekor holati farqli 0 — voqeadan emas");
        output.Should().Contain("Jadval farqi voqeasiz (import/sozlama): 1 qator").And.Contain("Kunbay qatorda farq: yo'q").And.Contain("TO'XTASH");
    }

    /// <summary>
    /// M2: yopiq oyda yaqin takror — haqiqiy tarix (telefon v1, eski qo'lda kiritilgan; A10 dan o'tmagan), faqat ma'lumot. Lekin yopiq oy
    /// AYNAN mos bo'lishi shart (R2): qator farqi — voqea bilan «tushuntirilgan» bo'lsa ham (K &gt; 0) — kod 3.
    /// </summary>
    protected async Task Closed_month_near_duplicates_are_information_only_but_any_row_difference_stops()
    {
        var w = await SeedAsync(closeOctober: true);
        await AddEventsAsync(w, (w.Guard, AttendanceType.In, At(1, 8, 11), Guid.NewGuid()));
        var (code, output) = await DiffAsync(w);
        code.Should().Be(AdminCli.Ok, output);
        output.Should().Contain("(yopiq)").And.Contain("Farq yo'q")
            .And.Contain("Yaqin takror (≤2 daq): 1 — tabel 1 (1) (yopiq oy — ma'lumot)" + Environment.NewLine).And.NotContain("TO'XTASH");
        Pairs(output).Should().ContainSingle().Which.Should().Be(
            "  tabel 1 · 2026-10-01 · Keldi · 08:10:00 (fayl, qo'lda) ↔ 08:11:00 (merge, qurilma) → bekor: 08:11:00", "yopiq oyda ham — ma'lumot, belgi bilan");

        // Import xatosi kabi: muzlatilgan qator fayldagidan farq qiladi (08:11 voqeasi uni «tushuntirgandek» — K = 1)
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            (await db.Lines.SingleAsync(l => l.PeriodId == w.Period && l.EmployeeId == w.Guard)).BasePay += 1_000;
            await db.SaveChangesAsync();
        }
        (code, output) = await DiffAsync(w);
        code.Should().Be(PeriodDiff.Stop, output);
        Rows(output).Should().ContainSingle().Which.Should().StartWith("  tabel 1 · Jadval · fayl ")
            .And.EndWith("· farq +1 000 · tushuntirish: faylda yo'q 1, bekor holati farqli 0");
        output.Should().Contain("Yopiq oyda farq: 1 qator").And.NotContain("Jadval farqi voqeasiz").And.Contain("TO'XTASH");
    }

    protected async Task Bad_arguments_and_files_are_reported_without_touching_anything()
    {
        var w = await SeedAsync();
        (await CliAsync("period-diff")).Code.Should().Be(AdminCli.Usage);
        var (code, output) = await DiffAsync(w, month: 13);
        (code, output.Contains("--month")).Should().Be((AdminCli.Usage, true));
        (code, output) = await DiffAsync(w, file: Path.Combine(_root, "yo'q.json"));
        (code, output.Contains("Fayl o'qilmadi")).Should().Be((AdminCli.Failed, true));
        var broken = Path.Combine(_root, "buzilgan.json");
        await File.WriteAllTextAsync(broken, "{ \"schemaVersion\": 1, ");
        (await DiffAsync(w, file: broken)).Code.Should().Be(AdminCli.Failed);
        (code, output) = await DiffAsync(w, month: 5);
        (code, output.Contains("Faylda 2026-05 oyi")).Should().Be((AdminCli.Failed, true));
        (code, output) = await CliAsync("period-diff", "--installation", Guid.NewGuid().ToString(), "--year", "2026", "--month", "10", "--against", w.File);
        (code, output.Contains("O'rnatma topilmadi")).Should().Be((AdminCli.Failed, true));
    }
}

public sealed class PeriodDiffTests : PeriodDiffScenarios
{
    protected override TestServer CreateServer() => new()
    {
        Settings = new Dictionary<string, string> { [MaintenanceMode.CacheSecondsSetting] = "0" },
    };

    [Fact] public Task Only_changed_rows_are_listed_by_tabel_and_daily_or_missing_rows_stop_() => Only_changed_rows_are_listed_by_tabel_and_daily_or_missing_rows_stop();
    [Fact] public Task Near_duplicate_live_events_are_listed_by_tabel_and_stop_() => Near_duplicate_live_events_are_listed_by_tabel_and_stop();
    [Fact] public Task Schedule_row_difference_is_explained_by_events_otherwise_stops_() => Schedule_row_difference_is_explained_by_events_otherwise_stops();
    [Fact] public Task Near_pairs_are_listed_one_per_line_with_source_kind_and_the_copy_to_void_() => Near_pairs_are_listed_one_per_line_with_source_kind_and_the_copy_to_void();
    [Fact] public Task Closed_month_near_duplicates_are_information_only_but_any_row_difference_stops_() => Closed_month_near_duplicates_are_information_only_but_any_row_difference_stops();
    [Fact] public Task Bad_arguments_and_files_are_reported_without_touching_anything_() => Bad_arguments_and_files_are_reported_without_touching_anything();
}

/// <summary>Xuddi shu ssenariylar PostgreSQL'da — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class PeriodDiffPostgresTests : PeriodDiffScenarios
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer() => string.IsNullOrWhiteSpace(Admin)
        ? null
        : new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString)
        {
            Settings = new Dictionary<string, string> { [MaintenanceMode.CacheSecondsSetting] = "0" },
        };

    protected override async Task CleanupAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact] public Task Only_changed_rows_are_listed_by_tabel_and_daily_or_missing_rows_stop_() => Only_changed_rows_are_listed_by_tabel_and_daily_or_missing_rows_stop();
    [PostgresFact] public Task Near_duplicate_live_events_are_listed_by_tabel_and_stop_() => Near_duplicate_live_events_are_listed_by_tabel_and_stop();
    [PostgresFact] public Task Schedule_row_difference_is_explained_by_events_otherwise_stops_() => Schedule_row_difference_is_explained_by_events_otherwise_stops();
    [PostgresFact] public Task Near_pairs_are_listed_one_per_line_with_source_kind_and_the_copy_to_void_() => Near_pairs_are_listed_one_per_line_with_source_kind_and_the_copy_to_void();
    [PostgresFact] public Task Closed_month_near_duplicates_are_information_only_but_any_row_difference_stops_() => Closed_month_near_duplicates_are_information_only_but_any_row_difference_stops();
    [PostgresFact] public Task Bad_arguments_and_files_are_reported_without_touching_anything_() => Bad_arguments_and_files_are_reported_without_touching_anything();
}
