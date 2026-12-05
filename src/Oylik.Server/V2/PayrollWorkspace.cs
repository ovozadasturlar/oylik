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
public sealed class PayrollWorkspace(ServerDb db, TimeProvider clock, IOptions<ServerOptions> options)
{
    public const string CopiedFromAttendanceComment = "Davomatdan ko'chirildi";

    public ServerDb Db => db;
    public TimeProvider Clock => clock;
    public Guid InstallationId { get; private set; }
    public InstallationSettings SettingsRow { get; private set; } = null!;
    public Domain.AppSettings Settings { get; private set; } = null!;
    public TimeZoneInfo Zone { get; } = ResolveZone(options.Value.TimeZone);
    public List<Domain.Employee> Staff { get; private set; } = [];
    public List<Domain.PayrollPeriod> Periods { get; private set; } = [];
    public List<Domain.Branch> Branches { get; private set; } = [];
    public Dictionary<Guid, Domain.WorkSchedule> Schedules { get; private set; } = [];
    private List<Domain.EmployeeScheduleAssignment> _assignments = [];
    private List<Domain.ScheduleOverride> _overrides = [];
    private List<Domain.ExcusedDay> _excused = [];
    private readonly List<Domain.AttendanceEvent> _events = [];
    private (DateTimeOffset From, DateTimeOffset To)? _eventWindow;
    private IReadOnlyDictionary<Guid, Domain.EmployeeAttendance>? _analysis;

    public DateTimeOffset Now => clock.GetUtcNow();
    public DateOnly Today => Domain.AttendanceRules.LocalDate(Now, Zone);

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
        SettingsRow = await db.Settings.FirstOrDefaultAsync(s => s.InstallationId == installationId)
                      ?? await CreateSettingsAsync(installationId);
        Settings = ToAppSettings(SettingsRow);
        Staff = await Of(db.Staff).ToListAsync();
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

    /// <summary>Oylar (± 1 kun — tungi smena) davomati xotirada bo'lishini ta'minlaydi; oyna faqat kengayadi.</summary>
    public async Task EnsureEventsAsync(IEnumerable<Domain.MonthKey> months)
    {
        var keys = months.ToList();
        if (keys.Count == 0)
            return;
        var from = new DateTimeOffset(keys.Min().FirstDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-2);
        var to = new DateTimeOffset(keys.Max().Next().FirstDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(2);
        if (_eventWindow is { } w)
        {
            if (from >= w.From && to <= w.To)
                return;
            from = from < w.From ? from : w.From;
            to = to > w.To ? to : w.To;
        }
        var rows = await db.Events.AsNoTracking()
            .Where(e => e.InstallationId == InstallationId && e.OccurredAtUtc >= from && e.OccurredAtUtc < to)
            .ToListAsync();
        _events.Clear();
        _events.AddRange(rows.Select(ToDomain));
        _eventWindow = (from, to);
        _analysis = null;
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
    };

    public IEnumerable<Domain.AttendanceEvent> Events => _events;

    // ---------- Davomat va jadval (A1–A8, H9–H14) ----------

    public IReadOnlyDictionary<Guid, Domain.EmployeeAttendance> Analysis =>
        _analysis ??= Domain.AttendanceRules.AnalyzeAll(_events, Zone, Now, MaxPairResolver());

    private Func<Guid, Func<DateOnly, TimeSpan>?> MaxPairResolver()
    {
        var scheduled = Staff.Where(e => e.PayMode == Domain.PayMode.Schedule).Select(e => e.Id).ToHashSet();
        return id => scheduled.Contains(id) ? Domain.AttendanceRules.ScheduleMaxPair(ContextFor(id)) : null;
    }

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

    /// <summary>Yangi xodim tabeli: o'rnatmada eng kattasi + 1 (server markaziy — diapazon kerak emas).</summary>
    public int NextTabelNo() => Staff.Select(e => e.TabelNo).DefaultIfEmpty(0).Max() + 1;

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
    public async Task SaveAsync(Domain.PayrollEngine engine, V2Caller caller, Guid? periodId = null)
    {
        RecalculateOpenSchedules();
        db.ChangeTracker.DetectChanges();
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
        {
            if (entry.Metadata.FindProperty(ServerDb.InstallationColumn) is not null
                && entry.Property(ServerDb.InstallationColumn).CurrentValue is Guid g && g == Guid.Empty)
                entry.Property(ServerDb.InstallationColumn).CurrentValue = InstallationId;
        }
        foreach (var a in engine.Audit)
        {
            var (employeeId, auditPeriod) = Owner(a);
            V2Audit.Add(db, caller, a.At, a.Entity, a.EntityId, a.Field, a.OldValue, a.NewValue, a.Comment,
                employeeId, auditPeriod ?? periodId);
        }
        engine.Audit.Clear();
        await db.SaveChangesAsync();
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
