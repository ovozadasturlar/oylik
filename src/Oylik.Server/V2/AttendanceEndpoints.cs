using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// docs/api-v2.md §5: davomat — A1–A8 (juftlash, ish kuni, soat), A9 maslahat, A10–A12, H12 holatlari serverda (Core AttendanceRules,
/// ScheduleCalculator); desktop natijani ko'rsatadi. Audit sahifalash (5.9).
/// Rollar: Bugun — hamma (Qorovul ham); oy jadvali / kun — Admin/Buxgalter/Rahbar; tasdiqlash ro'yxati, qo'lda voqea, bekor qilish —
/// Admin/Buxgalter; audit — Admin/Buxgalter.
/// </summary>
public static class AttendanceEndpoints
{
    public const string ManualSource = "qo'lda";
    public const int MaxNoteLength = 200;

    public static void Map(WebApplication app)
    {
        var all = new[] { UserRole.Admin, UserRole.Buxgalter, UserRole.Rahbar, UserRole.Qorovul };
        app.MapGet(ApiV2.Routes.Attendance, Month).RequireUser(PayrollEndpoints.Readers);
        app.MapGet(ApiV2.Routes.AttendanceDay, Day).RequireUser(PayrollEndpoints.Readers);
        app.MapGet(ApiV2.Routes.AttendanceToday, Today).RequireUser(all);
        app.MapGet(ApiV2.Routes.AttendancePending, Pending).RequireUser(PayrollEndpoints.Writers);
        app.MapPost(ApiV2.Routes.AttendanceEvents, AddManual).RequireUser(PayrollEndpoints.Writers);
        app.MapPost(ApiV2.Routes.AttendanceEvents + "/{id:guid}/void", Void).RequireUser(PayrollEndpoints.Writers);
        app.MapGet(ApiV2.Routes.Audit, Audit).RequireUser(PayrollEndpoints.Writers);
    }

    private static async Task<IResult> RunAsync(HttpContext http, PayrollWorkspace ws, Func<V2Caller, Task<IResult>> action)
    {
        var caller = V2Caller.Get(http);
        try
        {
            await ws.LoadAsync(caller.InstallationId);
            return await action(caller);
        }
        catch (Domain.DomainException ex)
        {
            return PayrollEndpoints.Problem(ex);
        }
        catch (OverflowException)
        {
            return V2Limits.Overflow(); // B4 (2e)
        }
    }

    // ---------- Voqea DTO (manba nomi bilan) ----------

    private static async Task<Dictionary<Guid, string>> SourcesAsync(ServerDb db, Guid installationId) =>
        await db.Devices.AsNoTracking().Where(d => d.InstallationId == installationId).ToDictionaryAsync(d => d.Id, d => d.Name);

    public static EventV2Dto ToDto(AttendanceEvent e, IReadOnlyDictionary<Guid, string> sources) => new(
        e.Id, e.Type, e.OccurredAt,
        e.DeviceId is { } d ? sources.GetValueOrDefault(d, "?") : ManualSource,
        e.DeviceId, e.DeviceId is null, e.Note, e.IsVoided, e.VoidReason,
        e.ReceivedAt - e.OccurredAt > Domain.AttendanceRules.ClockSkewWarning);

    private static string? Planned(Domain.ShiftWindow? w, TimeZoneInfo zone) =>
        w is null ? null : $"{TimeZoneInfo.ConvertTime(w.Start, zone):HH:mm}–{TimeZoneInfo.ConvertTime(w.End, zone):HH:mm}";

    private static string? Tabel(Domain.Employee e) => e.TabelNo > 0 ? e.TabelNo.ToString(CultureInfo.InvariantCulture) : null;

    // ---------- Oy jadvali (TZ 8) ----------

    /// <summary>
    /// Kun holati: kunbay — ≥ HoursPerDay Full, ≥ yarmi Partial, kamroq Missing, ichkarida Inside, juftsiz voqea OpenNoOut;
    /// jadvalli — H12 (Off, NotStarted, Late, Present → Inside, DoneYellow → Partial, Absent/DoneRed → Missing, DoneGreen → Full, Excused).
    /// </summary>
    private static Task<IResult> Month(int year, int month, Guid? employeeId, HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, async caller =>
    {
        if (month is < 1 or > 12 || year is < 2000 or > 2100)
            return V2Results.Validation("Oy noto'g'ri.");
        var key = new Domain.MonthKey(year, month);
        await ws.EnsureEventsAsync([key]);
        var first = key.FirstDay;
        var last = first.AddMonths(1).AddDays(-1);
        var marks = ws.Events.Where(e => e.IsManual || e.IsVoided)
            .GroupBy(e => (e.EmployeeId, Date: Domain.AttendanceRules.LocalDate(e.OccurredAt, ws.Zone)))
            .ToDictionary(g => g.Key, g => (Manual: g.Any(e => e.IsManual), Voided: g.Any(e => e.IsVoided)));
        var withEvents = ws.Events.Where(e => { var d = Domain.AttendanceRules.LocalDate(e.OccurredAt, ws.Zone); return d >= first && d <= last; })
            .Select(e => e.EmployeeId).ToHashSet();
        var thresholds = new Domain.StatusThresholds(ws.Settings.AbsentAfterMinutes, ws.Settings.GreenPercent, ws.Settings.YellowPercent);
        // Kun istisnolari (dam / boshqa smena / sababli) — menyuda «olib tashlash» va sababli kun turi uchun
        var overrides = ws.Overrides.Where(o => o.Date >= first && o.Date <= last).Select(o => (o.EmployeeId, o.Date))
            .Concat(ws.Excused.Where(x => x.Date >= first && x.Date <= last).Select(x => (x.EmployeeId, x.Date))).ToHashSet();
        var excused = ws.Excused.Where(x => x.Date >= first && x.Date <= last)
            .GroupBy(x => (x.EmployeeId, x.Date)).ToDictionary(g => g.Key, g => g.Last().Kind == Domain.ExcusedKind.Paid);
        var rows = new List<AttendanceEmployeeDto>();
        foreach (var employee in ws.Staff.Where(e => (e.IsActive || withEvents.Contains(e.Id)) && (employeeId is null || e.Id == employeeId))
                     .OrderBy(e => e.FullName, Domain.NameComparer.Instance))
        {
            var analysis = ws.Analysis.GetValueOrDefault(employee.Id);
            var orphanDays = analysis?.OrphanOuts.Select(o => Domain.AttendanceRules.LocalDate(o.OccurredAt, ws.Zone)).ToHashSet() ?? [];
            var schedule = employee.PayMode == Domain.PayMode.Schedule;
            var ctx = schedule ? ws.ContextFor(employee.Id) : null;
            var result = schedule ? Domain.ScheduleCalculator.Calculate(key, employee.MonthlySalary, analysis?.Pairs ?? [], ctx!, ws.PolicyFor(employee)) : null;
            var days = new List<AttendanceDayDto>();
            var total = 0;
            for (var d = first; d <= last; d = d.AddDays(1))
            {
                var day = analysis?.Day(d);
                var minutes = day?.Minutes ?? 0;
                total += minutes;
                marks.TryGetValue((employee.Id, d), out var mark);
                var hasOverride = overrides.Contains((employee.Id, d));
                var needsConfirm = orphanDays.Contains(d) || day?.Pairs.Any(p => p.Status == Domain.PairStatus.OpenNoOut) == true;
                if (needsConfirm)
                {
                    days.Add(new AttendanceDayDto(d, DayStatus.OpenNoOut, minutes, null, null, mark.Manual, mark.Voided, HasOverride: hasOverride));
                    continue;
                }
                if (schedule)
                {
                    var status = Domain.ScheduleCalculator.Status(d, ctx!, analysis?.Pairs ?? [], ws.Now, ws.PolicyFor(employee).GraceMinutes, thresholds);
                    var planned = result!.Day(d);
                    var state = status.State switch
                    {
                        Domain.ShiftState.Off => minutes > 0 ? DayStatus.Full : DayStatus.Off,
                        Domain.ShiftState.NotStarted => DayStatus.NotStarted,
                        Domain.ShiftState.Late => DayStatus.Late,
                        Domain.ShiftState.Present => DayStatus.Inside,
                        Domain.ShiftState.DoneYellow => DayStatus.Partial,
                        Domain.ShiftState.Absent or Domain.ShiftState.DoneRed => DayStatus.Missing,
                        Domain.ShiftState.DoneGreen => DayStatus.Full,
                        _ => DayStatus.Excused,
                    };
                    var late = status.State is Domain.ShiftState.Late or Domain.ShiftState.Present or Domain.ShiftState.DoneGreen
                        or Domain.ShiftState.DoneYellow or Domain.ShiftState.DoneRed && status.Minutes > 0 ? status.Minutes : (int?)null;
                    days.Add(new AttendanceDayDto(d, state, planned?.WorkedMinutes ?? minutes, late is > 0 ? late : null,
                        Planned(status.Shift ?? planned?.Shift, ws.Zone), mark.Manual, mark.Voided,
                        state == DayStatus.Excused ? excused.GetValueOrDefault((employee.Id, d), true) : null, hasOverride));
                    continue;
                }
                if (day is null || day.Pairs.Count == 0)
                {
                    days.Add(new AttendanceDayDto(d, DayStatus.None, 0, null, null, mark.Manual, mark.Voided, HasOverride: hasOverride));
                    continue;
                }
                var hours = day.Hours;
                var kind = day.Pairs.Any(p => p.Status == Domain.PairStatus.Inside) ? DayStatus.Inside
                    : hours >= ws.Settings.HoursPerDay ? DayStatus.Full
                    : hours >= ws.Settings.HoursPerDay / 2m ? DayStatus.Partial
                    : DayStatus.Missing;
                days.Add(new AttendanceDayDto(d, kind, minutes, null, null, mark.Manual, mark.Voided, HasOverride: hasOverride));
            }
            var summary = analysis?.Summarize(key, ws.Settings.HoursPerDay) ?? Domain.AttendanceMonthSummary.Empty;
            rows.Add(new AttendanceEmployeeDto(employee.Id, employee.FullName, Tabel(employee), PayrollEndpoints.ModeOf(employee.PayMode),
                employee.BranchId, days, summary.AttendedDays, total));
        }
        return Results.Ok(new AttendanceMonthDto(year, month, first, last, rows));
    });

    /// <summary>Kun tafsiloti: shu sanadagi barcha voqealar (bekor qilinganlar ham) + shu ish kuni juftliklari (tungi smena Out'i ham).</summary>
    private static Task<IResult> Day(Guid employeeId, string date, HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, async caller =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return V2Results.Validation("Sana yyyy-MM-dd bo'lsin.");
        if (ws.Staff.All(e => e.Id != employeeId))
            return V2Results.NotFound("Xodim topilmadi.");
        await ws.EnsureEventsAsync([new Domain.MonthKey(day.Year, day.Month)]);
        var attendance = ws.Analysis.GetValueOrDefault(employeeId)?.Day(day);
        var ids = ws.Events.Where(e => e.EmployeeId == employeeId && Domain.AttendanceRules.LocalDate(e.OccurredAt, ws.Zone) == day)
            .Select(e => e.Id).ToHashSet();
        foreach (var p in attendance?.Pairs ?? [])
        {
            ids.Add(p.In.Id);
            if (p.Out is not null)
                ids.Add(p.Out.Id);
        }
        var sources = await SourcesAsync(ws.Db, caller.InstallationId);
        var rows = await ws.Db.Events.AsNoTracking().Where(e => e.InstallationId == caller.InstallationId && ids.Contains(e.Id)).ToListAsync();
        var events = rows.OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.Type).Select(e => ToDto(e, sources)).ToList();
        var pairs = (attendance?.Pairs ?? []).Select(p => new PairDto(p.In.OccurredAt, p.Out?.OccurredAt, p.Minutes, p.Status != Domain.PairStatus.Complete)).ToList();
        return Results.Ok(new DayDetailDto(employeeId, day, events, pairs, attendance?.Minutes ?? 0));
    });

    // ---------- Bugun paneli (TZ 8 s7, H12) ----------

    private static Task<IResult> Today(HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, _ =>
    {
        var today = ws.Today;
        var thresholds = new Domain.StatusThresholds(ws.Settings.AbsentAfterMinutes, ws.Settings.GreenPercent, ws.Settings.YellowPercent);
        List<TodayEmployeeDto> inside = [], left = [], late = [], absent = [];
        foreach (var employee in ws.Staff.Where(e => e.IsActive).OrderBy(e => e.FullName, Domain.NameComparer.Instance))
        {
            var a = ws.Analysis.GetValueOrDefault(employee.Id);
            var status = employee.PayMode == Domain.PayMode.Schedule
                ? Domain.ScheduleCalculator.Status(today, ws.ContextFor(employee.Id), a?.Pairs ?? [], ws.Now, ws.PolicyFor(employee).GraceMinutes, thresholds)
                : null;
            var planned = Planned(status?.Shift, ws.Zone);
            var lateMinutes = status is { State: Domain.ShiftState.Present, Minutes: > 0 } ? status.Minutes : (int?)null;
            if (a?.CurrentInside is { } pair)
                inside.Add(new TodayEmployeeDto(employee.Id, employee.FullName, pair.In.OccurredAt, lateMinutes, planned));
            else if (a?.Day(today) is { HasComplete: true } day)
                left.Add(new TodayEmployeeDto(employee.Id, employee.FullName, day.Pairs.Last(p => p.Out is not null).Out!.OccurredAt, day.Minutes, planned));
            else if (status is { State: Domain.ShiftState.Late })
                late.Add(new TodayEmployeeDto(employee.Id, employee.FullName, null, status.Minutes, planned));
            else if (status is null or { State: Domain.ShiftState.Absent or Domain.ShiftState.DoneRed })
                absent.Add(new TodayEmployeeDto(employee.Id, employee.FullName, null, null, planned));
        }
        return Task.FromResult(Results.Ok(new TodayDto(ws.Now, inside, left, late, absent)));
    });

    // ---------- Tasdiqlash kerak (A2–A4) ----------

    private static Task<IResult> Pending(HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, async caller =>
    {
        var issues = ws.Analysis.Values.SelectMany(a => a.Issues).OrderByDescending(i => i.Event.OccurredAt).ToList();
        var ids = issues.Select(i => i.Event.Id).ToList();
        var rows = await ws.Db.Events.AsNoTracking().Where(e => e.InstallationId == caller.InstallationId && ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id);
        var sources = await SourcesAsync(ws.Db, caller.InstallationId);
        var names = ws.Staff.ToDictionary(e => e.Id, e => e.FullName);
        var withIssues = issues.Select(i => i.EmployeeId).ToHashSet();
        var byEmployee = ws.Events.Where(e => withIssues.Contains(e.EmployeeId)).GroupBy(e => e.EmployeeId).ToDictionary(g => g.Key, g => g.ToList());
        return Results.Ok(issues.Where(i => rows.ContainsKey(i.Event.Id)).Select(i =>
        {
            // 0.3.5: oraliq va taklif — shu oraliqdagi vaqt har doim juftlik hosil qiladi (taklif aylanib qolmaydi)
            var window = ws.WindowFor(i, byEmployee.GetValueOrDefault(i.EmployeeId) ?? []);
            return new PendingEventDto(ToDto(rows[i.Event.Id], sources), i.EmployeeId, names.GetValueOrDefault(i.EmployeeId, "?"),
                i.Kind == Domain.AttendanceIssueKind.OpenNoOut ? PendingKind.OpenNoOut : PendingKind.OrphanOut,
                window is null ? null : ws.SuggestFor(i, window), window?.Start, window?.End);
        }).ToList());
    });

    /// <summary>Oraliq matni (xato xabari uchun) — mahalliy HH:mm; chegaralar boshqa-boshqa kunda bo'lsa sana bilan.</summary>
    private static string WindowText(Domain.PairingWindow window) =>
        window.Start.Date == window.End.Date ? $"{window.Start:HH:mm} – {window.End:HH:mm}" : $"{window.Start:dd.MM HH:mm} – {window.End:dd.MM HH:mm}";

    /// <summary>
    /// 0.3.5: <see cref="CreateManualEventRequest.ResolvesEventId"/> — Tasdiqlash ro'yxatidan: voqea shu xodimniki, hozir ham juftsiz, tur mos va
    /// vaqt oraliqda bo'lsagina yoziladi (null). Hal bo'lgan (juftlashgan yoki bekor qilingan) — 409 ALREADY_RESOLVED; qolgani — 400 OUTSIDE_WINDOW.
    /// </summary>
    private static async Task<IResult?> CheckResolvesAsync(CreateManualEventRequest req, Guid resolves, Guid installationId, PayrollWorkspace ws)
    {
        var target = await ws.Db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.Id == resolves && e.InstallationId == installationId);
        if (target is null || target.EmployeeId != req.EmployeeId)
            return V2Results.Problem(StatusCodes.Status400BadRequest, ProblemCodes.OutsideWindow, "Tasdiqlanadigan voqea bu xodimniki emas.");
        await ws.EnsureEventsAsync([new Domain.MonthKey(target.OccurredAt.Year, target.OccurredAt.Month)]);
        var issue = ws.Analysis.GetValueOrDefault(req.EmployeeId)?.Issues.FirstOrDefault(i => i.Event.Id == resolves);
        if (issue is null)
            return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.AlreadyResolved, "Bu voqea allaqachon hal qilingan — ro'yxat yangilandi.");
        var expected = issue.Kind == Domain.AttendanceIssueKind.OpenNoOut ? AttendanceType.Out : AttendanceType.In;
        if (req.Type != expected)
            return V2Results.Problem(StatusCodes.Status400BadRequest, ProblemCodes.OutsideWindow,
                expected == AttendanceType.Out ? "Bu voqea uchun Ketdi qo'shiladi." : "Bu voqea uchun Keldi qo'shiladi.");
        if (ws.WindowFor(issue) is not { } window)
            return V2Results.Problem(StatusCodes.Status400BadRequest, ProblemCodes.OutsideWindow, "Oraliq yo'q — ortiqcha voqeani bekor qiling.");
        return window.Contains(req.OccurredAt)
            ? null
            : V2Results.Problem(StatusCodes.Status400BadRequest, ProblemCodes.OutsideWindow, $"Vaqt {WindowText(window)} oralig'ida bo'lsin.");
    }

    // ---------- A11: qo'lda voqea va bekor qilish ----------

    /// <summary>Qo'lda voqea (DeviceId yo'q, izoh bilan). Yopiq oyga ham yoziladi — oylik H10 bo'yicha muzlagan.</summary>
    /// <summary>
    /// A11. B4 (3a): <see cref="CreateManualEventRequest.Id"/> — idempotentlik kaliti (voqea Id'si). Shu Id li qo'lda voqea shu o'rnatmada
    /// bor va xodim, tur, vaqt, izoh bir xil → o'sha qaytadi (bekor qilingan bo'lsa ham — joriy holati); farqli (yoki telefon/terminal
    /// voqeasi, boshqa o'rnatma) → 409 ID_CONFLICT.
    /// </summary>
    private static async Task<IResult> AddManual(CreateManualEventRequest req, HttpContext http, PayrollWorkspace ws, WriteGate gate, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        if (req.OccurredAt == default || !Enum.IsDefined(req.Type) || req.Id == Guid.Empty)
            return V2Results.Validation("Voqea ma'lumoti noto'g'ri.");
        if (req.Note is { Length: > MaxNoteLength })
            return V2Results.Validation("Izoh 200 belgidan oshmasin.");
        using var lease = await http.RequestServices.GetRequiredService<PayrollGate>().EnterAsync(caller.InstallationId);
        await ws.LoadAsync(caller.InstallationId);
        if (req.Id is { } requestId && await ws.Db.Events.FirstOrDefaultAsync(e => e.Id == requestId) is { } done)
            return done.InstallationId == caller.InstallationId && done.DeviceId is null && done.EmployeeId == req.EmployeeId
                   && done.Type == req.Type && Math.Abs(done.OccurredAt.UtcTicks - req.OccurredAt.UtcTicks) < 10 // PostgreSQL — mikrosekund
                   && done.Note == PayrollEndpoints.TrimmedNote(req.Note)
                ? Results.Ok(ToDto(done, await SourcesAsync(ws.Db, caller.InstallationId)))
                : V2Results.IdConflict("Bu Id bilan boshqa voqea allaqachon saqlangan.");
        if (ws.Staff.FirstOrDefault(e => e.Id == req.EmployeeId) is not { } employee)
            return V2Results.NotFound("Xodim topilmadi.");
        await ws.EnsureEventsAsync([new Domain.MonthKey(req.OccurredAt.Year, req.OccurredAt.Month)]);
        if (req.ResolvesEventId is { } resolves && await CheckResolvesAsync(req, resolves, caller.InstallationId, ws) is { } rejected)
            return rejected; // idempotentlik kalitidan KEYIN — takror so'rov avvalgi natijani oladi

        var engine = new Domain.AttendanceEngine(ws.Clock);
        var domainEvent = engine.AddManual(employee, req.Type == AttendanceType.In ? Domain.AttendanceEventType.In : Domain.AttendanceEventType.Out,
            req.OccurredAt, req.Note, req.Id);
        AttendanceEvent row;
        await gate.Lock.WaitAsync(); // Seq — o'rnatmalararo yagona hisoblagich
        try
        {
            row = new AttendanceEvent
            {
                Seq = await Endpoints.NextSeqAsync(ws.Db),
                Id = domainEvent.Id,
                InstallationId = caller.InstallationId,
                EmployeeId = employee.Id,
                Type = req.Type,
                OccurredAt = req.OccurredAt,
                ReceivedAt = ws.Now,
                Note = domainEvent.Note,
            };
            ws.Db.Events.Add(row);
            domainEvent.ReceivedAt = row.ReceivedAt;
            ws.PutEvent(domainEvent);
            await ws.SaveAsync(engine.Audit, caller, syncSnapshots: false);
        }
        finally
        {
            gate.Lock.Release();
        }
        NudgeAfterEvent(sync, ws, caller, row);
        return Results.Ok(ToDto(row, await SourcesAsync(ws.Db, caller.InstallationId)));
    }

    private static async Task<IResult> Void(Guid id, VoidEventRequest req, HttpContext http, PayrollWorkspace ws, WriteGate gate, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > Endpoints.MaxReasonLength)
            return V2Results.Validation("Sabab majburiy (200 belgigacha).");
        using var lease = await http.RequestServices.GetRequiredService<PayrollGate>().EnterAsync(caller.InstallationId);
        await ws.LoadAsync(caller.InstallationId);
        var row = await ws.Db.Events.FirstOrDefaultAsync(e => e.Id == id && e.InstallationId == caller.InstallationId);
        if (row is null)
            return V2Results.NotFound("Voqea topilmadi.");
        await ws.EnsureEventsAsync([new Domain.MonthKey(row.OccurredAt.Year, row.OccurredAt.Month)]);
        var domainEvent = PayrollWorkspace.ToDomain(row);
        var engine = new Domain.AttendanceEngine(ws.Clock);
        try
        {
            engine.Void(ws.Staff.FirstOrDefault(e => e.Id == row.EmployeeId), domainEvent, req.Reason);
        }
        catch (Domain.DomainException ex)
        {
            return PayrollEndpoints.Problem(ex);
        }
        await gate.Lock.WaitAsync();
        try
        {
            row.IsVoided = true;
            row.VoidedAt = domainEvent.VoidedAt;
            row.VoidReason = domainEvent.VoidReason;
            row.Seq = await Endpoints.NextSeqAsync(ws.Db);
            ws.PutEvent(domainEvent);
            await ws.SaveAsync(engine.Audit, caller, syncSnapshots: false);
        }
        finally
        {
            gate.Lock.Release();
        }
        NudgeAfterEvent(sync, ws, caller, row);
        return Results.Ok(ToDto(row, await SourcesAsync(ws.Db, caller.InstallationId)));
    }

    private static void NudgeAfterEvent(SyncNotifier sync, PayrollWorkspace ws, V2Caller caller, AttendanceEvent row)
    {
        sync.Nudge(caller.InstallationId, SyncTopic.Events, row.Seq);
        foreach (var p in ws.Periods.Where(p => !p.IsClosed))
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: p.Id); // A9 maslahat / H10 jadvalli qatorlar
    }

    // ---------- Audit (5.9) ----------

    /// <summary>Eng yangisidan; <c>after</c> — oldingi sahifaning <c>next</c> kursori; <c>limit</c> ≤ 500.</summary>
    private static async Task<IResult> Audit(DateTimeOffset? from, DateTimeOffset? to, Guid? employeeId, string? after, int? limit, HttpContext http, ServerDb db)
    {
        var caller = V2Caller.Get(http);
        var take = Math.Clamp(limit ?? ApiV2.MaxPageSize, 1, ApiV2.MaxPageSize);
        var query = db.AuditLog.AsNoTracking().Where(a => a.InstallationId == caller.InstallationId);
        if (from is { } f)
            query = query.Where(a => a.At >= f);
        if (to is { } t)
            query = query.Where(a => a.At < t);
        if (employeeId is { } e)
            query = query.Where(a => a.EmployeeId == e);
        if (!string.IsNullOrEmpty(after))
        {
            if (!long.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var cursor))
                return V2Results.Validation("Kursor noto'g'ri.");
            query = query.Where(a => a.Id < cursor);
        }
        var page = await query.OrderByDescending(a => a.Id).Take(take + 1).ToListAsync();
        var items = page.Take(take).Select(a => new AuditEntryDto(a.Id, a.At, a.UserLogin, a.Machine, $"{a.Entity}.{a.Field}", a.EmployeeId,
            a.Comment, a.OldValue, a.NewValue)).ToList();
        return Results.Ok(new AuditPageDto(items, page.Count > take ? page[take - 1].Id.ToString(CultureInfo.InvariantCulture) : null));
    }
}
