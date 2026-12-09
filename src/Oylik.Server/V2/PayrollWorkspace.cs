using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// Bitta o'rnatma oylik ma'lumotining yozuvlari bir vaqtda bittadan (yuklash → Core qoidalari → saqlash). Server bitta jarayon.
/// </summary>
public sealed class PayrollGate
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public async Task<IDisposable> EnterAsync(Guid installationId)
    {
        var gate = _locks.GetOrAdd(installationId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                gate.Release();
        }
    }
}

/// <summary>
/// So'rov ichida o'rnatmaning oylik «ish maydoni» — desktop PayrollService'ning server nusxasi: xodimlar, oylar (qator, avans),
/// tarmoqlar, jadvallar va davomat xotiraga yuklanadi; o'zgarishlar <see cref="Domain.PayrollEngine"/> (TZ §4: R1–R11, H9/H10)
/// orqali; saqlashda ochiq oylarning jadvalli qatorlari qayta hisoblanadi (H10) va audit chaqiruvchi nomi bilan yoziladi.
/// 60–150 xodim × bir necha yil — xotirada bemalol.
/// </summary>
public sealed class PayrollWorkspace
{
    private readonly ServerDb db;
    private readonly TimeProvider clock;

    public PayrollWorkspace(ServerDb db, TimeProvider clock, IOptions<ServerOptions> options)
    {
        this.db = db;
        Zone = ResolveZone(options.Value.TimeZone);
        this.clock = new ZonedClock(clock, Zone); // Core: GetLocalNow / LocalTimeZone — o'rnatma vaqti (konteyner UTC)
    }

    /// <summary>Asosiy soat + o'rnatma zonasi (Core'dagi LocalTimeZone/GetLocalNow uchun).</summary>
    private sealed class ZonedClock(TimeProvider inner, TimeZoneInfo zone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override TimeZoneInfo LocalTimeZone => zone;
    }

    public const string CopiedFromAttendanceComment = "Davomatdan ko'chirildi";

    public ServerDb Db => db;
    public TimeProvider Clock => clock;
    public Guid InstallationId { get; private set; }
    public InstallationSettings SettingsRow { get; private set; } = null!;
    public Domain.AppSettings Settings { get; private set; } = null!;
    public TimeZoneInfo Zone { get; }
    public List<Domain.Employee> Staff { get; private set; } = [];
    public List<Domain.PayrollPeriod> Periods { get; private set; } = [];
    public List<Domain.Branch> Branches { get; private set; } = [];
    public Dictionary<Guid, Domain.WorkSchedule> Schedules { get; private set; } = [];
    private List<Domain.EmployeeScheduleAssignment> _assignments = [];
    private List<Domain.ScheduleOverride> _overrides = [];
    private List<Domain.ExcusedDay> _excused = [];
    private readonly List<Domain.AttendanceEvent> _events = [];
    private List<(DateTimeOffset From, DateTimeOffset To)> _eventWindows = []; // yuklangan oraliqlar (birlashtirilgan, UTC)
    private List<Guid>? _eventEmployees; // N3: tor yuklash — faqat shu xodimlar voqealari (null — hammasi)
    private bool _partial; // N3: LoadForIngestAsync — faqat qayta hisob + SaveChanges uchun (SaveAsync emas)
    private IReadOnlyDictionary<Guid, Domain.EmployeeAttendance>? _analysis;

    public DateTimeOffset Now => clock.GetUtcNow();
    public DateOnly Today => Domain.AttendanceRules.LocalDate(Now, Zone);

    /// <summary>
    /// Voqea oyi — o'rnatma mintaqasidagi mahalliy sana bo'yicha (PostgreSQL OccurredAt'ni UTC qaytaradi: 01.12 02:00 +05 = 30.11 21:00 UTC —
    /// UTC oyi noyabr, juftlash va davomat esa dekabr).
    /// </summary>
    public Domain.MonthKey MonthOf(DateTimeOffset t)
    {
        var day = Domain.AttendanceRules.LocalDate(t, Zone);
        return new Domain.MonthKey(day.Year, day.Month);
    }

    /// <summary>Sozlamadagi zona (default Asia/Tashkent); topilmasa — +05:00 (O'zbekistonda yozgi vaqt yo'q).</summary>
    public static TimeZoneInfo ResolveZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
            }
        }
        return TimeZoneInfo.CreateCustomTimeZone("UZ+05", TimeSpan.FromHours(5), "UZ", "UZ");
    }

    private IQueryable<T> Of<T>(IQueryable<T> set) where T : class =>
        set.Where(x => EF.Property<Guid>(x, ServerDb.InstallationColumn) == InstallationId);

    /// <summary>Hammasi (davomatsiz) — davomat <see cref="EnsureEventsAsync"/> bilan kerakli oylar uchun.</summary>
    public async Task LoadAsync(Guid installationId)
    {
        InstallationId = installationId;
        if (_partial)
            ResetEvents(); // tor yuklashdan keyin — voqealar faqat bir necha xodimniki edi
        (_partial, _eventEmployees) = (false, null);
        SettingsRow = await db.Settings.FirstOrDefaultAsync(s => s.InstallationId == installationId)
                      ?? await CreateSettingsAsync(installationId);
        Settings = ToAppSettings(SettingsRow);
        Staff = await Of(db.Staff).ToListAsync();
        RetiredTabels = await LoadRetiredTabelsAsync();
        Periods = await Of(db.Periods).Include(p => p.Lines).ThenInclude(l => l.Advances).ToListAsync();
        Branches = await Of(db.Branches).ToListAsync();
        Schedules = (await Of(db.Schedules).ToListAsync()).ToDictionary(s => s.Id);
        _assignments = await Of(db.ScheduleAssignments).ToListAsync();
        _overrides = await Of(db.ScheduleOverrides).ToListAsync();
        _excused = await Of(db.ExcusedDays).ToListAsync();
        await EnsureEventsAsync(Periods.Where(p => !p.IsClosed).Select(p => p.Key).Append(new Domain.MonthKey(Today.Year, Today.Month)));
    }

    /// <summary>B1 dan oldingi o'rnatma (seed'siz) — sozlamalar qatori shu yerda yaratiladi.</summary>
    private async Task<InstallationSettings> CreateSettingsAsync(Guid installationId)
    {
        var name = await db.Installations.Where(i => i.Id == installationId).Select(i => i.Name).FirstOrDefaultAsync() ?? "";
        var row = new InstallationSettings { InstallationId = installationId, CompanyName = name, UpdatedAt = Now };
        db.Settings.Add(row);
        return row;
    }

    public void UseSettings(Domain.AppSettings settings)
    {
        Settings = settings;
        _analysis = null;
    }

    public static Domain.AppSettings ToAppSettings(InstallationSettings s) => new()
    {
        InstallationId = s.InstallationId,
        CompanyName = s.CompanyName,
        DaysInMonth = s.DaysInMonth,
        HoursPerDay = s.HoursPerDay,
        ShortInputEnabled = s.ShortInputEnabled,
        LateGraceMinutes = s.LateGraceMinutes,
        AbsentAfterMinutes = s.AbsentAfterMinutes,
        GreenPercent = s.GreenPercent,
        YellowPercent = s.YellowPercent,
        OvertimePolicy = s.OvertimePolicy,
        OvertimeValue = s.OvertimeValue,
    };

    /// <summary>
    /// Oy chegarasidan tashqari yuklanadigan zaxira (tungi smena: oy oxiridagi In'ning Out'i keyingi oyda). Juftlik chegarasi —
    /// smena + <see cref="Api.ShiftPairingSlack"/> (sutkalik → 28 soat) — undan katta: oy ichidagi In bilan zaxiradan tashqaridagi
    /// voqea juftlashmaydi.
    /// </summary>
    public static readonly TimeSpan EventMargin = TimeSpan.FromDays(2);

    /// <summary>
    /// So'ralgan oylar davomati xotirada bo'lishini ta'minlaydi (#10): har oy alohida — mahalliy zona chegaralarida
    /// ± <see cref="EventMargin"/>; faqat hali yuklanmagan qismlar so'raladi. Oylar orasidagi voqealar yuklanmaydi (eski oy ochilsa —
    /// o'sha oydan bugungacha hammasi emas). Natija bir xil: juftlash har xodimda ketma-ket, zaxiradagi birinchi voqeadan keyin holat
    /// (ochiq In bor/yo'q) oldingi voqealarga bog'liq emas, oy ichidagi In'ning juftlashish masofasi zaxiradan qisqa.
    /// </summary>
    public async Task EnsureEventsAsync(IEnumerable<Domain.MonthKey> months)
    {
        var requested = Merge(months.Distinct().Select(MonthWindow));
        var missing = requested.SelectMany(w => Subtract(w, _eventWindows)).ToList();
        if (missing.Count == 0)
            return;
        var have = _events.Select(e => e.Id).ToHashSet(); // PutEvent qo'shgan (oynadan tashqari) voqea takrorlanmasin
        foreach (var (from, to) in missing)
        {
            var query = db.Events.AsNoTracking()
                .Where(e => e.InstallationId == InstallationId && e.OccurredAtUtc >= from && e.OccurredAtUtc < to);
            if (_eventEmployees is { } only)
                query = query.Where(e => only.Contains(e.EmployeeId));
            var rows = await query.ToListAsync();
            _events.AddRange(rows.Where(r => have.Add(r.Id)).Select(ToDomain));
        }
        _eventWindows = Merge(_eventWindows.Concat(requested));
        _analysis = null;
    }

    /// <summary>Oy oynasi (UTC — Npgsql timestamptz faqat 0 offset oladi): mahalliy oy boshi − zaxira … keyingi oy boshi + zaxira.</summary>
    private (DateTimeOffset From, DateTimeOffset To) MonthWindow(Domain.MonthKey key) =>
        ((LocalMidnight(key.FirstDay) - EventMargin).ToUniversalTime(), (LocalMidnight(key.Next().FirstDay) + EventMargin).ToUniversalTime());

    private DateTimeOffset LocalMidnight(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local));
    }

    /// <summary>Kesishgan/tutash oraliqlar birlashtiriladi (vaqt bo'yicha tartibda).</summary>
    private static List<(DateTimeOffset From, DateTimeOffset To)> Merge(IEnumerable<(DateTimeOffset From, DateTimeOffset To)> windows)
    {
        var merged = new List<(DateTimeOffset From, DateTimeOffset To)>();
        foreach (var w in windows.OrderBy(w => w.From))
        {
            if (merged.Count > 0 && w.From <= merged[^1].To)
                merged[^1] = (merged[^1].From, w.To > merged[^1].To ? w.To : merged[^1].To);
            else
                merged.Add(w);
        }
        return merged;
    }

    /// <summary><paramref name="window"/> ning <paramref name="loaded"/> qoplamagan qismlari.</summary>
    private static IEnumerable<(DateTimeOffset From, DateTimeOffset To)> Subtract((DateTimeOffset From, DateTimeOffset To) window,
        IEnumerable<(DateTimeOffset From, DateTimeOffset To)> loaded)
    {
        var from = window.From;
        foreach (var l in loaded.OrderBy(l => l.From))
        {
            if (l.To <= from || l.From >= window.To)
                continue;
            if (l.From > from)
                yield return (from, l.From);
            from = l.To;
            if (from >= window.To)
                yield break;
        }
        if (from < window.To)
            yield return (from, window.To);
    }

    public static Domain.AttendanceEvent ToDomain(AttendanceEvent e) => new()
    {
        Id = e.Id,
        EmployeeId = e.EmployeeId,
        Type = e.Type == AttendanceType.In ? Domain.AttendanceEventType.In : Domain.AttendanceEventType.Out,
        OccurredAt = e.OccurredAt,
        DeviceId = e.DeviceId,
        ReceivedAt = e.ReceivedAt,
        ServerSeq = e.Seq,
        IsVoided = e.IsVoided,
        VoidedAt = e.VoidedAt,
        VoidReason = e.VoidReason,
        Note = e.Note,
    };

    public IEnumerable<Domain.AttendanceEvent> Events => _events;

    /// <summary>Yangi/o'zgargan voqea (qo'lda, bekor) — tahlil qayta quriladi (H10 qayta hisob shu bilan).</summary>
    public void PutEvent(Domain.AttendanceEvent e)
    {
        _events.RemoveAll(x => x.Id == e.Id);
        _events.Add(e);
        _analysis = null;
    }

    public IReadOnlyList<Domain.EmployeeScheduleAssignment> Assignments => _assignments;
    public IReadOnlyList<Domain.ScheduleOverride> Overrides => _overrides;
    public IReadOnlyList<Domain.ExcusedDay> Excused => _excused;

    public void Add(Domain.EmployeeScheduleAssignment a) { db.ScheduleAssignments.Add(a); _assignments.Add(a); _analysis = null; }
    public void Remove(Domain.EmployeeScheduleAssignment a) { db.ScheduleAssignments.Remove(a); _assignments.Remove(a); _analysis = null; }
    public void Add(Domain.ScheduleOverride o) { db.ScheduleOverrides.Add(o); _overrides.Add(o); _analysis = null; }
    public void Remove(Domain.ScheduleOverride o) { db.ScheduleOverrides.Remove(o); _overrides.Remove(o); _analysis = null; }
    public void Add(Domain.ExcusedDay x) { db.ExcusedDays.Add(x); _excused.Add(x); }
    public void Remove(Domain.ExcusedDay x) { db.ExcusedDays.Remove(x); _excused.Remove(x); }

    public void AddSchedule(Domain.WorkSchedule s) { db.Schedules.Add(s); Schedules[s.Id] = s; }
    public void RemoveSchedule(Domain.WorkSchedule s) { db.Schedules.Remove(s); Schedules.Remove(s.Id); }
    public void AddBranch(Domain.Branch b) { db.Branches.Add(b); Branches.Add(b); }
    public void RemoveBranch(Domain.Branch b) { db.Branches.Remove(b); Branches.Remove(b); }

    public void RemoveEmployee(Domain.Employee e)
    {
        foreach (var a in _assignments.Where(x => x.EmployeeId == e.Id).ToList()) Remove(a);
        foreach (var o in _overrides.Where(x => x.EmployeeId == e.Id).ToList()) Remove(o);
        foreach (var x in _excused.Where(x => x.EmployeeId == e.Id).ToList()) Remove(x);
        db.Staff.Remove(e);
        Staff.Remove(e);
        if (e.TabelNo > 0)
            RetiredTabels.Add(e.TabelNo); // snapshot nofaol bo'ladi, tabelni saqlaydi
    }

    /// <summary>H14: telefon «Ichkarida» chegarasi — jadvalli xodimda smenadan; kunbayda null.</summary>
    public int? MaxShiftMinutesFor(Domain.Employee employee) => employee.PayMode != Domain.PayMode.Schedule
        ? null
        : Domain.AttendanceRules.MaxShiftMinutesFor(_assignments.Where(a => a.EmployeeId == employee.Id), Schedules,
            _overrides.Where(o => o.EmployeeId == employee.Id), Today.AddDays(-1));

    // ---------- Davomat va jadval (A1–A8, H9–H14) ----------

    public IReadOnlyDictionary<Guid, Domain.EmployeeAttendance> Analysis =>
        _analysis ??= Domain.AttendanceRules.AnalyzeAll(_events, Zone, Now, MaxPairResolver());

    private Func<Guid, Func<DateOnly, TimeSpan>?> MaxPairResolver()
    {
        var scheduled = Staff.Where(e => e.PayMode == Domain.PayMode.Schedule).Select(e => e.Id).ToHashSet();
        return id => scheduled.Contains(id) ? Domain.AttendanceRules.ScheduleMaxPair(ContextFor(id)) : null;
    }

    /// <summary>0.3.5: Tasdiqlash oralig'i — juftlash bilan aynan bir xil chegara (<see cref="MaxPairResolver"/>: kunbay A2, jadvalli H14).</summary>
    /// <param name="employeeEvents">Shu xodim voqealari (ko'p issue uchun oldindan guruhlangan); null — hammasi.</param>
    public Domain.PairingWindow? WindowFor(Domain.AttendanceIssue issue, IEnumerable<Domain.AttendanceEvent>? employeeEvents = null) =>
        Domain.AttendanceRules.PairingWindowFor(issue, employeeEvents ?? _events, Zone, MaxPairResolver()(issue.EmployeeId));

    /// <summary>0.3.5: taklif (oraliq ichida yoki null) — jadvalli xodimda smenadan, bo'lmasa 18:00 / 08:00.</summary>
    public DateTimeOffset? SuggestFor(Domain.AttendanceIssue issue, Domain.PairingWindow window) =>
        Domain.AttendanceRules.SuggestResolveTime(issue, window, Zone,
            Staff.FirstOrDefault(e => e.Id == issue.EmployeeId) is { PayMode: Domain.PayMode.Schedule } ? ContextFor(issue.EmployeeId) : null);

    public Domain.ScheduleContext ContextFor(Guid employeeId) => new(
        _assignments.Where(a => a.EmployeeId == employeeId),
        Schedules,
        _overrides.Where(o => o.EmployeeId == employeeId),
        _excused.Where(x => x.EmployeeId == employeeId),
        Zone);

    public Domain.Employee EmployeeOf(Domain.PayrollLine line) => line.Employee ?? Staff.First(e => e.Id == line.EmployeeId);

    public Domain.SchedulePolicy PolicyFor(Domain.Employee employee) => Domain.PayrollEngine.PolicyFor(Settings, employee);

    /// <summary>Jadvalli qator oy hisobi — ochiq oyda joriy siyosat, yopiq oyda qatorda muzlatilgani (H10).</summary>
    public Domain.ScheduleMonthResult CalculateSchedule(Domain.PayrollPeriod period, Domain.PayrollLine line)
    {
        var employee = EmployeeOf(line);
        var pairs = Analysis.TryGetValue(employee.Id, out var a) ? a.Pairs : [];
        var policy = period.IsClosed
            ? new Domain.SchedulePolicy(line.GraceMinutes, line.OvertimePolicy, line.OvertimeValue)
            : PolicyFor(employee);
        return Domain.ScheduleCalculator.Calculate(period.Key, line.MonthlySalary, pairs, ContextFor(employee.Id), policy);
    }

    /// <summary>H10: ochiq oylardagi jadvalli qatorlar jonli; yopiq oylar — hech qachon.</summary>
    public void RecalculateOpenSchedules()
    {
        foreach (var period in Periods.Where(p => !p.IsClosed))
            foreach (var line in period.Lines.Where(l => l.PayMode == Domain.PayMode.Schedule))
                Domain.PayrollEngine.ApplySchedule(period, line, CalculateSchedule(period, line));
    }

    /// <summary>
    /// B4 (2a): voqea qabul qilingandan / bekor qilingandan keyin (telefon v1 POST/void, agent taps) — <paramref name="employees"/>
    /// (voqealari o'zgargan xodimlar) bo'yicha. N3: ish shu xodimlarning ochiq oydagi qatorlariga qarab:
    /// <list type="bullet">
    /// <item>ochiq oyda qatori yo'q — hech narsa (turtki ham yo'q): oy sahifasida ular yo'q, tasdiqlanmagan voqealar soni ham faqat
    /// qatordagi xodimlarniki;</item>
    /// <item>qatori bor, jadvalli emas (kunbay) — qayta hisob yo'q (Jami Kun × stavka, voqeaga bog'liq emas), faqat
    /// <c>Nudge(Payroll)</c> o'sha oylarga: oy sahifasidagi davomat ustunlari (kelgan kun, soat), A9 maslahat va tasdiqlanmagan voqealar
    /// soni voqeadan o'zgaradi, desktop oy sahifasi esa Events turtkisida qayta o'qimaydi;</item>
    /// <item>jadvalli — <see cref="PayrollGate"/> ostida (WriteGate'dan KEYIN, ushlab turmasdan — tartib: PayrollGate → WriteGate)
    /// faqat ochiq oylar va faqat shu xodimlar yuklanadi (<see cref="LoadForIngestAsync"/>), qatorlari qayta hisoblanib saqlanadi
    /// (H10), so'ng <c>Nudge(Payroll)</c>.</item>
    /// </list>
    /// Boshqa xodimlar qatoriga tegilmaydi (RowVersion o'zgarmaydi — buxgalter tahriri 409 olmaydi). Saqlangan qiymat to'liq yuklash
    /// bilan bir xil; o'qish baribir har safar qayta hisoblaydi.
    /// N5: voqealar allaqachon saqlangan — bu yerdagi HAR QANDAY xato (baza, vaqt, Core) logga yoziladi va yutiladi: javob 200,
    /// telefon/agent qayta urinmaydi. Xatodan keyin ham turtki yuboriladi (oy noma'lum bo'lsa — Id'siz).
    /// </summary>
    public static async Task RefreshAfterIngestAsync(IServiceProvider services, Guid installationId, IEnumerable<Guid> employees)
    {
        var sync = services.GetRequiredService<SyncNotifier>();
        List<Guid>? periods = null;
        PayrollWorkspace? ws = null;
        try
        {
            ws = services.GetRequiredService<PayrollWorkspace>();
            var lines = await ws.OpenLinesOfAsync(installationId, employees.Distinct().ToList());
            periods = lines.Select(l => l.PeriodId).Distinct().ToList();
            var scheduled = lines.Where(l => l.Schedule).Select(l => l.EmployeeId).Distinct().ToList();
            if (scheduled.Count > 0)
            {
                using (await services.GetRequiredService<PayrollGate>().EnterAsync(installationId))
                {
                    await ws.LoadForIngestAsync(installationId, scheduled);
                    ws.RecalculateOpenSchedules();
                    await ws.Db.SaveChangesAsync();
                }
            }
        }
        catch (Exception ex) // N5: voqea baribir qabul qilingan
        {
            services.GetService<ILoggerFactory>()?.CreateLogger("Oylik.Payroll")
                .LogError(ex, "Voqeadan keyin jadvalli qatorlarni qayta hisoblash bajarilmadi: o'rnatma {InstallationId}", installationId);
            try
            {
                ws?.Db.ChangeTracker.Clear();
            }
            catch (ObjectDisposedException)
            {
                // so'rov tugagan — tozalash shart emas
            }
            if (periods is null)
            {
                sync.Nudge(installationId, SyncTopic.Payroll); // oy aniqlanmadi — ochiq oy sahifasi qayta o'qisin
                return;
            }
        }
        foreach (var id in periods!)
            sync.Nudge(installationId, SyncTopic.Payroll, id: id); // H10: jadvalli qatorlar; davomat ustunlari, A9 maslahat
    }

    /// <summary>N3: xodimlarning ochiq oylardagi qatorlari (oy, xodim, jadvallimi) — kuzatuvsiz, ikki kichik so'rov, navbatsiz.</summary>
    internal async Task<List<(Guid PeriodId, Guid EmployeeId, bool Schedule)>> OpenLinesOfAsync(Guid installationId, IReadOnlyCollection<Guid> employees)
    {
        if (employees.Count == 0)
            return [];
        var open = await db.Periods.AsNoTracking()
            .Where(p => EF.Property<Guid>(p, ServerDb.InstallationColumn) == installationId && p.Status != Domain.PeriodStatus.Closed)
            .Select(p => p.Id).ToListAsync();
        if (open.Count == 0)
            return [];
        var rows = await db.Lines.AsNoTracking()
            .Where(l => EF.Property<Guid>(l, ServerDb.InstallationColumn) == installationId && open.Contains(l.PeriodId) && employees.Contains(l.EmployeeId))
            .Select(l => new { l.PeriodId, l.EmployeeId, l.PayMode }).ToListAsync();
        return rows.Select(r => (r.PeriodId, r.EmployeeId, r.PayMode == Domain.PayMode.Schedule)).ToList();
    }

    /// <summary>
    /// N3: voqeadan keyingi qayta hisob uchun tor yuklash — sozlamalar, jadvallar, ochiq oylar (faqat <paramref name="employees"/>
    /// ning jadvalli qatorlari, avanssiz), shu xodimlarning kartasi, biriktirish/istisno/sababli kunlari va voqealari (ochiq oylar +
    /// joriy oy oynasida, <see cref="LoadAsync"/> bilan bir xil). Natija to'liq yuklash bilan bir xil: juftlash har xodimda alohida
    /// (<see cref="Domain.AttendanceRules.AnalyzeAll"/>), jadvalli hisob faqat xodimning o'z ma'lumotidan. Faqat
    /// <see cref="RecalculateOpenSchedules"/> + <c>Db.SaveChangesAsync</c> uchun — <see cref="SaveAsync(List{Domain.AuditEntry}, V2Caller, Guid?, bool, IEnumerable{Guid}?)"/> emas.
    /// </summary>
    public async Task LoadForIngestAsync(Guid installationId, IReadOnlyCollection<Guid> employees)
    {
        InstallationId = installationId;
        var ids = employees.ToList();
        ResetEvents();
        (_partial, _eventEmployees) = (true, ids);
        SettingsRow = await db.Settings.FirstOrDefaultAsync(s => s.InstallationId == installationId)
                      ?? await CreateSettingsAsync(installationId);
        Settings = ToAppSettings(SettingsRow);
        Staff = await Of(db.Staff).Where(e => ids.Contains(e.Id)).ToListAsync();
        Periods = await Of(db.Periods).Where(p => p.Status != Domain.PeriodStatus.Closed)
            .Include(p => p.Lines.Where(l => ids.Contains(l.EmployeeId) && l.PayMode == Domain.PayMode.Schedule))
            .ToListAsync();
        Branches = [];
        Schedules = (await Of(db.Schedules).ToListAsync()).ToDictionary(s => s.Id);
        _assignments = await Of(db.ScheduleAssignments).Where(a => ids.Contains(a.EmployeeId)).ToListAsync();
        _overrides = await Of(db.ScheduleOverrides).Where(o => ids.Contains(o.EmployeeId)).ToListAsync();
        _excused = await Of(db.ExcusedDays).Where(x => ids.Contains(x.EmployeeId)).ToListAsync();
        await EnsureEventsAsync(Periods.Select(p => p.Key).Append(new Domain.MonthKey(Today.Year, Today.Month)));
    }

    private void ResetEvents()
    {
        _events.Clear();
        _eventWindows = [];
        _analysis = null;
    }

    /// <summary>H11: oydagi tasdiqlanmagan voqealar (OpenNoOut / OrphanOut) — yopishdan oldin ogohlantirish.</summary>
    public int UnconfirmedEventsCount(Domain.PayrollPeriod period)
    {
        var start = new DateTimeOffset(period.Key.FirstDay.ToDateTime(TimeOnly.MinValue), Zone.GetUtcOffset(period.Key.FirstDay.ToDateTime(TimeOnly.MinValue)));
        var end = start.AddDays(DateTime.DaysInMonth(period.Key.Year, period.Key.Month));
        var ids = period.Lines.Select(l => l.EmployeeId).ToHashSet();
        return Analysis.Values.Where(a => ids.Contains(a.EmployeeId)).SelectMany(a => a.Issues)
            .Count(i => i.Event.OccurredAt >= start && i.Event.OccurredAt < end);
    }

    /// <summary>H12: jadvalli xodim bugun «Kelmadi».</summary>
    public bool AbsentToday(Domain.Employee employee)
    {
        if (employee.PayMode != Domain.PayMode.Schedule)
            return false;
        var pairs = Analysis.GetValueOrDefault(employee.Id)?.Pairs ?? [];
        var status = Domain.ScheduleCalculator.Status(Today, ContextFor(employee.Id), pairs, Now, PolicyFor(employee).GraceMinutes,
            new Domain.StatusThresholds(Settings.AbsentAfterMinutes, Settings.GreenPercent, Settings.YellowPercent));
        return status.State == Domain.ShiftState.Absent;
    }

    // ---------- Qidiruv ----------

    public Domain.PayrollPeriod? FindPeriod(Guid id) => Periods.FirstOrDefault(p => p.Id == id);

    public Domain.PayrollPeriod? FindPeriod(Domain.MonthKey key) => Periods.FirstOrDefault(p => p.Key == key);

    public Domain.Branch? FindBranch(Guid? id) => id is { } x ? Branches.FirstOrDefault(b => b.Id == x) : null;

    public Domain.PayrollEngine NewEngine() => new(Settings, clock);

    /// <summary>Avtomatik tabel oralig'i: 1..<see cref="MaxAutoTabel"/> (qo'lda kiritilgan raqam cheklanmaydi).</summary>
    public const int MaxAutoTabel = 999_999;

    public const string AutoTabelExhausted = "Avtomatik tabel raqamlari tugadi (1–999 999) — raqamni qo'lda kiriting.";

    /// <summary>
    /// 0.3.4: yangi xodimning avtomatik tabeli — Xodimlar va Excel importi uchun bitta qoida, kompyuterdan (sayt diapazonidan) mustaqil:
    /// 1..<see cref="MaxAutoTabel"/> oralig'idagi eng kattasi + 1 (bo'sh — 1). Oraliqdan tashqari qo'lda berilgan raqam (masalan 1000001)
    /// keyingisiga ta'sir qilmaydi. Oraliq tugagan — null (<see cref="AutoTabelExhausted"/>).
    /// </summary>
    public int? NextTabelNo()
    {
        var next = Staff.Select(e => e.TabelNo).Concat(RetiredTabels).Where(t => t is >= 1 and <= MaxAutoTabel).DefaultIfEmpty(0).Max() + 1;
        return next > MaxAutoTabel ? null : next;
    }

    /// <summary>
    /// H1: o'chirilgan xodimlar (Staff'da yo'q, snapshot'i nofaol — v2 da o'chirilgan yoki import-legacy tombstone'i) tabellari. Snapshot
    /// tabelni saqlaydi (agent shu raqam bilan foydalanuvchini terminaldan o'chiradi), shuning uchun raqam yangi xodimga berilmaydi —
    /// aks holda agent bir tabelli ikki yozuvni (nofaol — o'chir, faol — yoz) tartibsiz bajarib, yangi xodimni terminaldan o'chirishi mumkin.
    /// Staff'da yo'q FAOL snapshot (eski v1 xodimi, Staff hali yaratilmagan) — band emas.
    /// </summary>
    public HashSet<int> RetiredTabels { get; private set; } = [];

    /// <summary>H1: tabel band — Staff'dagi (faol yoki nofaol) boshqa xodimda yoki o'chirilgan xodimda (<see cref="RetiredTabels"/>).</summary>
    public bool TabelTaken(int tabel, Guid? self = null) => Staff.Any(e => e.TabelNo == tabel && e.Id != self) || RetiredTabels.Contains(tabel);

    private async Task<HashSet<int>> LoadRetiredTabelsAsync()
    {
        var staffIds = Staff.Select(e => e.Id).ToHashSet();
        var retired = await db.Employees.AsNoTracking()
            .Where(e => e.InstallationId == InstallationId && !e.IsActive && e.TabelNo != null)
            .Select(e => new { e.EmployeeId, e.TabelNo }).ToListAsync();
        return retired.Where(e => !staffIds.Contains(e.EmployeeId))
            .Select(e => int.TryParse(e.TabelNo!.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : 0)
            .Where(t => t > 0).ToHashSet();
    }

    public void AddPeriod(Domain.PayrollPeriod period)
    {
        db.Periods.Add(period);
        Periods.Add(period);
    }

    public void AddEmployee(Domain.Employee employee)
    {
        db.Staff.Add(employee);
        Staff.Add(employee);
    }

    // ---------- Saqlash ----------

    /// <summary>
    /// H10 qayta hisob → yangi yozuvlarga o'rnatma Id → audit (chaqiruvchi, kompyuter, IP) → SaveChanges.
    /// Klient yuborgan eski rowVersion (ExpectRowVersion) bo'lsa — <see cref="DbUpdateConcurrencyException"/>.
    /// </summary>
    public Task<bool> SaveAsync(Domain.PayrollEngine engine, V2Caller caller, Guid? periodId = null, bool syncSnapshots = true,
        IEnumerable<Guid>? touchedEmployees = null) =>
        SaveAsync(engine.Audit, caller, periodId, syncSnapshots, touchedEmployees);

    /// <returns>v1 xodimlar snapshot'i (telefon/agent) o'zgardi — chaqiruvchi <c>Nudge(Employees)</c> yuboradi.</returns>
    public async Task<bool> SaveAsync(List<Domain.AuditEntry> audit, V2Caller caller, Guid? periodId = null, bool syncSnapshots = true,
        IEnumerable<Guid>? touchedEmployees = null)
    {
        if (_partial) // tor yuklashda Staff to'liq emas — snapshot sinxroni yo'q xodimni «o'chirilgan» deb belgilardi
            throw new InvalidOperationException("LoadForIngestAsync bilan yuklangan ish maydoni SaveAsync uchun emas.");
        RecalculateOpenSchedules();
        db.ChangeTracker.DetectChanges();
        var snapshotsChanged = syncSnapshots && await SyncSnapshotsAsync(touchedEmployees);
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
        {
            if (entry.Metadata.FindProperty(ServerDb.InstallationColumn) is not null
                && entry.Property(ServerDb.InstallationColumn).CurrentValue is Guid g && g == Guid.Empty)
                entry.Property(ServerDb.InstallationColumn).CurrentValue = InstallationId;
        }
        foreach (var a in audit)
        {
            var (employeeId, auditPeriod) = Owner(a);
            V2Audit.Add(db, caller, a.At, a.Entity, a.EntityId, a.Field, a.OldValue, a.NewValue, a.Comment,
                employeeId, auditPeriod ?? periodId);
        }
        audit.Clear();
        await db.SaveChangesAsync();
        return snapshotsChanged;
    }

    /// <summary>
    /// Staff → v1 xodimlar snapshot'i (telefon <c>GET /api/employees</c>, agent, voqea tekshiruvi): shu saqlashda o'zgargan xodimlar
    /// (karta, jadval biriktirish, istisno) va <paramref name="touched"/>. O'chirilgan xodim — snapshot'da nofaol (iz).
    /// </summary>
    internal async Task<bool> SyncSnapshotsAsync(IEnumerable<Guid>? touched)
    {
        var ids = new HashSet<Guid>(touched ?? []);
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;
            switch (entry.Entity)
            {
                case Domain.Employee e: ids.Add(e.Id); break;
                case Domain.EmployeeScheduleAssignment a: ids.Add(a.EmployeeId); break;
                case Domain.ScheduleOverride o: ids.Add(o.EmployeeId); break;
            }
        }
        if (ids.Count == 0)
            return false;
        var snapshots = await db.Employees.Where(s => s.InstallationId == InstallationId && ids.Contains(s.EmployeeId))
            .ToDictionaryAsync(s => s.EmployeeId);
        var changed = false;
        foreach (var id in ids)
        {
            var employee = Staff.FirstOrDefault(e => e.Id == id);
            snapshots.TryGetValue(id, out var snap);
            if (employee is null)
            {
                if (snap is { IsActive: true })
                {
                    snap.IsActive = false; // o'chirilgan — telefonlarda «tirilmasin»
                    snap.UpdatedAt = Now;
                    changed = true;
                }
                continue;
            }
            var tabel = employee.TabelNo > 0 ? employee.TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture) : snap?.TabelNo;
            var maxShift = MaxShiftMinutesFor(employee);
            if (snap is null)
            {
                db.Employees.Add(new EmployeeSnapshot
                {
                    InstallationId = InstallationId, EmployeeId = id, FullName = employee.FullName, Note = employee.Note,
                    IsActive = employee.IsActive, MaxShiftMinutes = maxShift, TabelNo = tabel, UpdatedAt = Now,
                });
                changed = true;
                continue;
            }
            if (snap.FullName == employee.FullName && snap.Note == employee.Note && snap.IsActive == employee.IsActive
                && snap.MaxShiftMinutes == maxShift && snap.TabelNo == tabel)
                continue;
            snap.FullName = employee.FullName;
            snap.Note = employee.Note;
            snap.IsActive = employee.IsActive;
            snap.MaxShiftMinutes = maxShift;
            snap.TabelNo = tabel;
            snap.UpdatedAt = Now;
            changed = true;
        }
        return changed;
    }

    /// <summary>Audit filtri uchun: yozuv qaysi xodim/oyga tegishli.</summary>
    private (Guid? Employee, Guid? Period) Owner(Domain.AuditEntry a)
    {
        switch (a.Entity)
        {
            case "Employee":
                return (a.EntityId, null);
            case "PayrollPeriod":
                return (null, a.EntityId);
            case Domain.AttendanceEngine.EntityName:
                return (_events.FirstOrDefault(e => e.Id == a.EntityId)?.EmployeeId, null);
            case "ScheduleOverride" or "ExcusedDay":
                return (a.EntityId, null); // Core: EntityId = xodim
            case "PayrollLine":
                foreach (var p in Periods)
                    if (p.Lines.FirstOrDefault(l => l.Id == a.EntityId) is { } line)
                        return (line.EmployeeId, p.Id);
                break;
            case "Advance":
                foreach (var p in Periods)
                    foreach (var l in p.Lines)
                        if (l.Advances.Any(x => x.Id == a.EntityId) || l.Id == RemovedAdvanceLine(a.EntityId))
                            return (l.EmployeeId, p.Id);
                break;
        }
        return (null, null);
    }

    /// <summary>O'chirilgan avansning qatori (Deleted holatdagi yozuvdan).</summary>
    private Guid? RemovedAdvanceLine(Guid advanceId) =>
        db.ChangeTracker.Entries<Domain.Advance>().FirstOrDefault(e => e.Entity.Id == advanceId)?.Entity.PayrollLineId;
}
