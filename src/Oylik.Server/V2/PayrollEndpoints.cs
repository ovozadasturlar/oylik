using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// docs/api-v2.md §3: oylik. Qoidalar — Oylik.Core (<see cref="Domain.PayrollEngine"/>): R1–R11, R8 zanjiri, H10 muzlatish.
/// Har yozuv: o'rnatma bo'yicha navbat (<see cref="PayrollGate"/>) → audit → <c>Nudge(Payroll, periodId)</c>.
/// Rollar: ko'rish — Admin/Buxgalter/Rahbar (Qorovul maoshsiz); yozish — Admin/Buxgalter; oy yopish/qayta ochish — Admin.
/// </summary>
public static class PayrollEndpoints
{
    public static readonly UserRole[] Readers = [UserRole.Admin, UserRole.Buxgalter, UserRole.Rahbar];
    public static readonly UserRole[] Writers = [UserRole.Admin, UserRole.Buxgalter];
    public static readonly UserRole[] Closers = [UserRole.Admin];

    /// <summary>Yopish ogohlantirishi (H11): <c>UNCONFIRMED_EVENTS:3</c> — klient o'z tilida ko'rsatadi.</summary>
    public const string UnconfirmedEventsWarning = "UNCONFIRMED_EVENTS";

    public const int MaxNoteLength = 100;
    public const int MaxImportRows = 2000;

    public static void Map(WebApplication app)
    {
        app.MapGet(ApiV2.Routes.Periods, ListPeriods).RequireUser(Readers);
        app.MapPost(ApiV2.Routes.Periods, CreatePeriod).RequireUser(Writers);
        app.MapGet(ApiV2.Routes.Periods + "/{id:guid}", GetPage).RequireUser(Readers);
        app.MapPost(ApiV2.Routes.Periods + "/{id:guid}/close", Close).RequireUser(Closers);
        app.MapPost(ApiV2.Routes.Periods + "/{id:guid}/reopen", Reopen).RequireUser(Closers);
        app.MapMethods(ApiV2.Routes.Periods + "/{id:guid}/lines/{employeeId:guid}", ["PATCH"], UpdateLine).RequireUser(Writers);
        app.MapDelete(ApiV2.Routes.Periods + "/{id:guid}/lines/{employeeId:guid}", RemoveLine).RequireUser(Writers);
        app.MapPost(ApiV2.Routes.Periods + "/{id:guid}/lines/{employeeId:guid}", AddLine).RequireUser(Writers);
        app.MapPost(ApiV2.Routes.Periods + "/{id:guid}/copy-attendance", CopyAttendance).RequireUser(Writers);
        app.MapGet(ApiV2.Routes.Periods + "/{id:guid}/advances", ListAdvances).RequireUser(Readers);
        app.MapPost(ApiV2.Routes.Periods + "/{id:guid}/advances", AddAdvance).RequireUser(Writers);
        app.MapDelete(ApiV2.Prefix + "/advances/{id:guid}", RemoveAdvance).RequireUser(Writers);
        app.MapGet(ApiV2.Routes.Periods + "/{id:guid}/sheet", Sheet).RequireUser(Readers);
        app.MapGet(ApiV2.Routes.Periods + "/{id:guid}/export", Export).RequireUser(Readers);
        app.MapPost(ApiV2.Routes.Import, Import).RequireUser(Writers).WithBodyLimit(BodyLimits.Import);
    }

    // ---------- Xatolar ----------

    /// <summary>Core qoidasi buzildi → ProblemDto (kod + o'zbekcha matn; klient kod bo'yicha o'z tilida ko'rsatadi).</summary>
    public static IResult Problem(Domain.DomainException ex) => ex.Error switch
    {
        Domain.DomainError.PeriodClosed => V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.PeriodClosed, ex.Message),
        Domain.DomainError.OpenPeriodExists => V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.PeriodOpenExists, ex.Message),
        Domain.DomainError.LineNotEmpty => V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.LineNotEmpty, ex.Message),
        Domain.DomainError.EmployeeHasHistory => V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.EmployeeHasHistory, ex.Message),
        Domain.DomainError.PeriodExists or Domain.DomainError.PreviousPeriodOpen or Domain.DomainError.NextPeriodClosed
            or Domain.DomainError.LineExists or Domain.DomainError.CarryOverReadOnly or Domain.DomainError.BranchInUse
            or Domain.DomainError.ScheduleInUse
            => V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, ex.Message, ex.Error.ToString()),
        _ => V2Results.Problem(StatusCodes.Status400BadRequest, ProblemCodes.Validation, ex.Message, ex.Error.ToString()),
    };

    /// <summary>Yuklash + navbat + Core istisnolari bir joyda. <paramref name="write"/> — yozuvchi (navbatda).</summary>
    private static async Task<IResult> RunAsync(HttpContext http, PayrollWorkspace ws, bool write, Func<V2Caller, Task<IResult>> action)
    {
        var caller = V2Caller.Get(http);
        IDisposable? lease = null;
        if (write)
            lease = await http.RequestServices.GetRequiredService<PayrollGate>().EnterAsync(caller.InstallationId);
        try
        {
            await ws.LoadAsync(caller.InstallationId);
            if (!write)
                ws.RecalculateOpenSchedules(); // B4 (2a): o'qish hech qachon eskirgan emas (saqlanmaydi — faqat javob uchun)
            return await action(caller);
        }
        catch (Domain.DomainException ex)
        {
            return Problem(ex);
        }
        catch (OverflowException)
        {
            return V2Limits.Overflow(); // B4 (2e): 500 emas; javob saqlashdan oldin hisoblangan (CheckSums)
        }
        finally
        {
            lease?.Dispose();
        }
    }

    // ---------- DTO ----------

    /// <summary>Core izoh normasi (Trim, bo'sh → null) — takror so'rov (B4 3a) maydonlarini solishtirish uchun.</summary>
    internal static string? TrimmedNote(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    public static PeriodDto ToDto(ServerDb db, Domain.PayrollPeriod p) =>
        new(p.Id, p.Year, p.Month, (PeriodStatus)(int)p.Status, p.ClosedAt, db.RowVersionOf(p));

    public static BranchDto ToDto(ServerDb db, Domain.Branch b) => new(b.Id, b.Name, b.SortOrder, db.RowVersionOf(b));

    public static AdvanceDto ToDto(Domain.Advance a, Guid employeeId) =>
        new(a.Id, employeeId, a.Date, a.Amount, a.Note, a.Kind == Domain.AdvanceKind.CarryOverDebt, a.CreatedAt);

    public static CalcMode ModeOf(Domain.PayMode mode) => mode == Domain.PayMode.Schedule ? CalcMode.Schedule : CalcMode.Daily;

    public static PayrollLineDto LineDto(PayrollWorkspace ws, Domain.PayrollPeriod period, Domain.PayrollLine line)
    {
        var employee = ws.EmployeeOf(line);
        var attendance = ws.Analysis.GetValueOrDefault(employee.Id)?.Summarize(period.Key, ws.Settings.HoursPerDay);
        var schedule = line.IsSchedule;
        return new PayrollLineDto(
            employee.Id,
            employee.FullName,
            employee.TabelNo > 0 ? employee.TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            line.BranchId,
            employee.IsActive,
            ModeOf(line.PayMode),
            line.MonthlySalary,
            line.DailyRate,
            line.DaysWorked,
            line.Total,
            line.AdvanceTotal,
            line.Remainder,
            line.Advances.Where(a => a.Kind == Domain.AdvanceKind.CarryOverDebt).Sum(a => a.Amount),
            line.Note,
            attendance?.AttendedDays,
            attendance?.TotalHours,
            schedule ? line.WorkedMinutes : null,
            schedule ? Domain.PayrollMath.RoundToSum(line.HourlyRate) : null,
            !period.IsClosed && ws.AbsentToday(employee),
            ws.Db.RowVersionOf(line),
            // R1: belgi xodim kartasida; yopiq oy qatori — o'sha paytdagi nusxa, bugungi belgi unga tegishli emas
            !period.IsClosed && employee.DailyRateIsManual);
    }

    public static PayrollSummaryDto SummaryOf(PayrollWorkspace ws, Domain.PayrollPeriod period)
    {
        var s = Domain.PeriodSummary.Of(period.Lines);
        return new PayrollSummaryDto(s.EmployeeCount, s.Total, s.AdvanceTotal, s.Remainder, s.DaysWorked,
            period.IsClosed ? 0 : ws.UnconfirmedEventsCount(period));
    }

    private static IEnumerable<Domain.PayrollLine> Ordered(PayrollWorkspace ws, Domain.PayrollPeriod period) =>
        period.Lines.OrderBy(l => ws.EmployeeOf(l).FullName, Domain.NameComparer.Instance);

    private static IResult PeriodNotFound() => V2Results.NotFound("Oy topilmadi.");

    /// <summary>B4 (2e): oy hisobi (Jami, qoldiq, xulosa) saqlashdan OLDIN — oshib ketsa OverflowException, hech narsa yozilmaydi.</summary>
    private static void CheckSums(Domain.PayrollPeriod period) => _ = Domain.PeriodSummary.Of(period.Lines);

    // ---------- Oylar ----------

    private static Task<IResult> ListPeriods(HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, _ =>
        Task.FromResult(Results.Ok(ws.Periods.OrderByDescending(p => p.Year).ThenByDescending(p => p.Month)
            .Select(p => ToDto(ws.Db, p) with { Summary = SummaryOf(ws, p) }).ToList()))); // TZ 5.5: yopiq — muzlatilgan qatorlardan, ochiq — joriy

    /// <summary>R5: ochiq oy bo'lsa — 409 PERIOD_OPEN_EXISTS; qatorlar faol xodimlardan.</summary>
    private static Task<IResult> CreatePeriod(CreatePeriodRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (req.Month is < 1 or > 12 || req.Year is < 2000 or > 2100)
                return V2Results.Validation("Oy noto'g'ri.");
            var engine = ws.NewEngine();
            var period = engine.CreatePeriod(new Domain.MonthKey(req.Year, req.Month), ws.Staff, ws.Periods);
            ws.AddPeriod(period);
            await ws.SaveAsync(engine, caller, period.Id);
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            return Results.Ok(ToDto(ws.Db, period));
        });

    private static Task<IResult> GetPage(Guid id, HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, async _ =>
    {
        if (ws.FindPeriod(id) is not { } period)
            return PeriodNotFound();
        await ws.EnsureEventsAsync([period.Key]);
        return Results.Ok(Page(ws, period));
    });

    public static PayrollPageDto Page(PayrollWorkspace ws, Domain.PayrollPeriod period)
    {
        var previous = ws.FindPeriod(period.Key.Previous());
        var next = ws.FindPeriod(period.Key.Next());
        return new PayrollPageDto(
            ToDto(ws.Db, period),
            Ordered(ws, period).Select(l => LineDto(ws, period, l)).ToList(),
            SummaryOf(ws, period),
            ws.Branches.OrderBy(b => b.SortOrder).ThenBy(b => b.Name, Domain.NameComparer.Instance).Select(b => ToDto(ws.Db, b)).ToList(),
            previous is null ? null : ToDto(ws.Db, previous),
            next is null ? null : ToDto(ws.Db, next));
    }

    /// <summary>
    /// R6 + H11: tasdiqlanmagan voqealar bo'lsa va <c>force</c> yo'q — oy yopilmaydi, javobda ogohlantirish. Yopishda jadvalli
    /// qatorlar oxirgi holat bilan hisoblanadi (H10) va muzlaydi; qarzdorlar keyingi oyga (R6.2–R6.4, kerak bo'lsa oy yaratiladi).
    /// </summary>
    private static Task<IResult> Close(Guid id, ClosePeriodRequest? req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindPeriod(id) is not { } period)
                return PeriodNotFound();
            period.EnsureOpen();
            Domain.PayrollEngine.EnsureNoPreviousOpen(period, ws.Periods);
            await ws.EnsureEventsAsync([period.Key]);
            var unconfirmed = ws.UnconfirmedEventsCount(period);
            if (unconfirmed > 0 && req?.Force != true)
                return Results.Ok(new ClosePeriodResponse(ToDto(ws.Db, period), [$"{UnconfirmedEventsWarning}:{unconfirmed}"]));

            ws.RecalculateOpenSchedules(); // H10: yopishdan oldin oxirgi holat — R6 qarzi to'g'ri Jami bilan
            var engine = ws.NewEngine();
            var result = engine.Close(period, ws.FindPeriod(period.Key.Next()), ws.Staff, ws.Periods);
            if (result.NextPeriodCreated)
                ws.AddPeriod(result.NextPeriod!);
            await ws.SaveAsync(engine, caller, period.Id);
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            if (result.NextPeriod is { } next)
                sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: next.Id);
            return Results.Ok(new ClosePeriodResponse(ToDto(ws.Db, period), []));
        });

    /// <summary>R8: shu oy va undan keyingi barcha yopiq oylar qayta ochiladi; qarz yozuvlari olib tashlanadi; H10 qayta hisob.</summary>
    private static Task<IResult> Reopen(Guid id, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindPeriod(id) is not { } period)
                return PeriodNotFound();
            if (!period.IsClosed)
                return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, "Oy ochiq.");
            var chain = Domain.PayrollEngine.ReopenChain(period, ws.Periods);
            await ws.EnsureEventsAsync(chain.Select(p => p.Key));
            var engine = ws.NewEngine();
            var result = engine.Reopen(period, ws.Periods);
            await ws.SaveAsync(engine, caller, period.Id);
            foreach (var p in result.Reopened)
                sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: p.Id);
            foreach (var p in result.Reopened.Select(p => ws.FindPeriod(p.Key.Next())).OfType<Domain.PayrollPeriod>().Except(result.Reopened))
                sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: p.Id);
            return Results.Ok(result.Reopened.OrderBy(p => p.Key).Select(p => ToDto(ws.Db, p)).ToList());
        });

    // ---------- Qator ----------

    /// <summary>
    /// Katak yozish: R2–R4 (Jami/Avans/Qoldiq hisoblanadi), R7 (yopiq oy — 409 PERIOD_CLOSED), R9.2 + R1 (oklad/stavka: qator oyi
    /// joriy oy yoki keyin — karta va keyingi ochiq oylar ham; o'tgan oy — faqat qator), R11 (kun 0–31, 0,5 qadam).
    /// <c>branchId</c> = <see cref="Guid.Empty"/> — tarmoqsiz.
    /// </summary>
    private static Task<IResult> UpdateLine(Guid id, Guid employeeId, UpdateLineRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindPeriod(id) is not { } period)
                return PeriodNotFound();
            if (period.FindLine(employeeId) is not { } line)
                return V2Results.NotFound("Qator topilmadi.");
            period.EnsureOpen();
            await ws.EnsureEventsAsync([period.Key]);
            if (ws.Db.RowVersionOf(line) != req.RowVersion)
                return V2Results.Conflict(new LineUpdateResponse(LineDto(ws, period, line), SummaryOf(ws, period)));
            if (req.Note is { Length: > MaxNoteLength })
                return V2Results.Validation($"Izoh {MaxNoteLength} belgidan oshmasin.");

            V2Limits.Money(req.MonthlySalary, "Oklad");
            V2Limits.Money(req.DailyRate, "Kunlik stavka");
            var engine = ws.NewEngine();
            var employee = ws.EmployeeOf(line);
            if (req.DaysWorked is { } days)
                engine.SetDaysWorked(period, line, days);
            if (req.MonthlySalary is { } salary)
                engine.SetMonthlySalary(period, line, employee, salary, ws.Periods);
            if (req.DailyRate is { } rate)
                engine.SetDailyRate(period, line, employee, rate, ws.Periods);
            if (req.Note is { } note)
            {
                var trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
                if (trimmed != line.Note)
                    engine.Log("PayrollLine", line.Id, "Note", line.Note, trimmed);
                engine.SetNote(period, line, note);
            }
            if (req.BranchId is { } branchId)
            {
                var branch = branchId == Guid.Empty ? null : ws.FindBranch(branchId);
                if (branchId != Guid.Empty && branch is null)
                    return V2Results.Validation("Tarmoq topilmadi.");
                engine.SetEmployeeBranch(employee, branch, ws.Periods, b => ws.FindBranch(b)?.Name);
            }
            CheckSums(period);
            await ws.SaveAsync(engine, caller, period.Id);
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            return Results.Ok(new LineUpdateResponse(LineDto(ws, period, line), SummaryOf(ws, period)));
        });

    /// <summary>R10: faqat kun 0 va avanssiz qator — aks holda 409 LINE_NOT_EMPTY.</summary>
    private static Task<IResult> RemoveLine(Guid id, Guid employeeId, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindPeriod(id) is not { } period)
                return PeriodNotFound();
            if (period.FindLine(employeeId) is not { } line)
                return V2Results.NotFound("Qator topilmadi.");
            ws.RecalculateOpenSchedules(); // B4 (2c): jadvalli qator — joriy Jami/daqiqa bo'yicha tekshiriladi (eskirgani emas)
            var engine = ws.NewEngine();
            engine.RemoveLine(period, line);
            ws.Db.Lines.Remove(line);
            await ws.SaveAsync(engine, caller, period.Id);
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            return Results.NoContent();
        });

    /// <summary>
    /// B4 (2c): faol xodimni ochiq oyga qo'shish (masalan bo'sh qatori olib tashlangan yoki qayta faollashtirilgan). Yopiq oy —
    /// 409 PERIOD_CLOSED; allaqachon bor — 409 VALIDATION (LineExists); nofaol — 400.
    /// </summary>
    private static Task<IResult> AddLine(Guid id, Guid employeeId, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindPeriod(id) is not { } period)
                return PeriodNotFound();
            if (ws.Staff.FirstOrDefault(e => e.Id == employeeId) is not { } employee)
                return V2Results.NotFound("Xodim topilmadi.");
            if (!employee.IsActive)
                return V2Results.Validation("Xodim nofaol — avval faollashtiring.");
            var engine = ws.NewEngine();
            var line = engine.AddLine(period, employee);
            await ws.SaveAsync(engine, caller, period.Id);
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            return Results.Ok(new LineUpdateResponse(LineDto(ws, period, line), SummaryOf(ws, period)));
        });

    /// <summary>A9: davomatdagi kelgan kunlar → Kun (kunbay qatorlar; jadvallilar o'zi hisoblanadi). Faqat farq qilganlari.</summary>
    private static Task<IResult> CopyAttendance(Guid id, CopyAttendanceRequest? req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindPeriod(id) is not { } period)
                return PeriodNotFound();
            period.EnsureOpen();
            await ws.EnsureEventsAsync([period.Key]);
            var only = req?.EmployeeIds is { Count: > 0 } ids ? ids.ToHashSet() : null;
            var engine = ws.NewEngine();
            var changed = new List<Domain.PayrollLine>();
            foreach (var line in Ordered(ws, period).Where(l => !l.IsSchedule && (only is null || only.Contains(l.EmployeeId))))
            {
                var attended = ws.Analysis.GetValueOrDefault(line.EmployeeId)?.Summarize(period.Key, ws.Settings.HoursPerDay).AttendedDays ?? 0;
                if (line.DaysWorked == attended)
                    continue;
                engine.SetDaysWorked(period, line, attended, PayrollWorkspace.CopiedFromAttendanceComment);
                changed.Add(line);
            }
            if (changed.Count > 0)
            {
                await ws.SaveAsync(engine, caller, period.Id);
                sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            }
            return Results.Ok(new CopyAttendanceResponse(changed.Count, changed.Select(l => LineDto(ws, period, l)).ToList(), SummaryOf(ws, period)));
        });

    // ---------- Avanslar (TZ 5.3) ----------

    private static Task<IResult> ListAdvances(Guid id, Guid? employeeId, HttpContext http, PayrollWorkspace ws) =>
        RunAsync(http, ws, write: false, _ =>
        {
            if (ws.FindPeriod(id) is not { } period)
                return Task.FromResult(PeriodNotFound());
            var list = period.Lines.Where(l => employeeId is null || l.EmployeeId == employeeId)
                .SelectMany(l => l.Advances.Select(a => ToDto(a, l.EmployeeId)))
                .OrderBy(a => a.Date).ThenBy(a => a.CreatedAt)
                .ToList();
            return Task.FromResult(Results.Ok(list));
        });

    /// <summary>
    /// B4 (3a): <see cref="CreateAdvanceRequest.Id"/> — idempotentlik kaliti. Shu Id li avans bor va oy, xodim, sana, summa, izoh bir xil →
    /// o'sha qaytadi (yangisi yozilmaydi, oy keyin yopilgan bo'lsa ham); farqli → 409 ID_CONFLICT.
    /// </summary>
    private static Task<IResult> AddAdvance(Guid id, CreateAdvanceRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (req.Id == Guid.Empty)
                return V2Results.Validation("Avans Id bo'sh bo'lmasin.");
            if (req.Id is { } requestId)
                foreach (var p in ws.Periods)
                    foreach (var l in p.Lines)
                        if (l.Advances.FirstOrDefault(a => a.Id == requestId) is { } done)
                            return p.Id == id && l.EmployeeId == req.EmployeeId && done.Kind == Domain.AdvanceKind.Cash && done.Date == req.Date
                                   && done.Amount == req.Amount && done.Note == TrimmedNote(req.Note)
                                ? Results.Ok(ToDto(done, l.EmployeeId))
                                : V2Results.IdConflict("Bu Id bilan boshqa avans allaqachon saqlangan.");
            if (ws.FindPeriod(id) is not { } period)
                return PeriodNotFound();
            if (period.FindLine(req.EmployeeId) is not { } line)
                return V2Results.NotFound("Qator topilmadi.");
            if (req.Note is { Length: > 200 })
                return V2Results.Validation("Izoh 200 belgidan oshmasin.");
            V2Limits.Money(req.Amount, "Avans");
            if (new Domain.MonthKey(req.Date.Year, req.Date.Month) != period.Key)
                return V2Results.Validation($"Avans sanasi {period.Key.DisplayName} ichida bo'lsin."); // B4 (2e)
            var engine = ws.NewEngine();
            var advance = engine.AddAdvance(period, line, req.Date, req.Amount, req.Note, req.Id);
            CheckSums(period);
            await ws.SaveAsync(engine, caller, period.Id);
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            return Results.Ok(ToDto(advance, line.EmployeeId));
        });

    /// <summary>O'tgan oy qarzi (R8) o'chirilmaydi — manba oyni qayta ochish kerak (409).</summary>
    private static Task<IResult> RemoveAdvance(Guid id, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            foreach (var period in ws.Periods)
                foreach (var line in period.Lines)
                    if (line.Advances.FirstOrDefault(a => a.Id == id) is { } advance)
                    {
                        var engine = ws.NewEngine();
                        engine.RemoveAdvance(period, line, advance);
                        ws.Db.Advances.Remove(advance);
                        await ws.SaveAsync(engine, caller, period.Id);
                        sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
                        return Results.NoContent();
                    }
            return V2Results.NotFound("Avans topilmadi.");
        });

    // ---------- Hisob varaqasi / vedomost (TZ 5.11) va eksport (5.8) ----------

    private static Task<IResult> Sheet(Guid id, Guid? employeeId, HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, async _ =>
    {
        if (ws.FindPeriod(id) is not { } period)
            return PeriodNotFound();
        await ws.EnsureEventsAsync([period.Key]);
        var s = ws.Settings;
        var policy = PaySheet.PolicyDto(s);
        var rows = Ordered(ws, period).Where(l => employeeId is null || l.EmployeeId == employeeId)
            .Select(l => PaySheet.Row(ws, period, l)).ToList();
        return Results.Ok(new PaySheetDto(ToDto(ws.Db, period), s.CompanyName, policy, rows));
    });

    private static Task<IResult> Export(Guid id, HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, _ =>
    {
        if (ws.FindPeriod(id) is not { } period)
            return Task.FromResult(PeriodNotFound());
        var rows = Ordered(ws, period).Select(l =>
        {
            var e = ws.EmployeeOf(l);
            return new ExportRowDto(e.FullName, e.TabelNo > 0 ? e.TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
                ws.FindBranch(l.BranchId)?.Name, l.MonthlySalary, l.DailyRate, l.DaysWorked, l.AdvanceTotal, l.Note,
                ModeOf(l.PayMode), l.Total, l.Remainder, l.WorkedMinutes, l.IsSchedule ? Domain.PayrollMath.RoundToSum(l.HourlyRate) : null); // H13.9
        }).ToList();
        return Task.FromResult(Results.Ok(new ExportDto(ToDto(ws.Db, period), ws.Settings.CompanyName, rows)));
    });

    // ---------- Excel import (TZ 5.7) ----------

    /// <summary>
    /// Fayl desktopda o'qiladi; bu yerga tuzilma. Xodim ism bo'yicha (katta-kichik harf, bo'shliqlar farqsiz) topiladi — yo'q bo'lsa
    /// yaratiladi (tabel: raqamli bo'lsa va bo'sh bo'lsa — o'sha, aks holda keyingisi); bor xodimning kartasi oy importida o'zgarmaydi (B4 2d).
    /// Oy yo'q bo'lsa yaratiladi (R5 tekshiruvi bilan); yopiq — 409 PERIOD_CLOSED. Qator: oklad, stavka, kun; avans — oyning 1-kuni.
    /// TZ 5.7 «faqat xodimlar» (<see cref="ImportRequest.EmployeesOnly"/>): karta (yangi xodim, oklad/stavka, tarmoq) — oy, qator, avans yozilmaydi.
    /// B4 (3a): <see cref="ImportRequest.RequestId"/> — bajarilgan bo'lsa (shu mazmun) avvalgi javob qaytadi, qayta bajarilmaydi (avans ikki
    /// marta qo'shilmaydi); boshqa mazmun → 409 ID_CONFLICT. Yozuv import bilan bitta saqlashda (<see cref="ImportRequestRecord"/>).
    /// </summary>
    private static Task<IResult> Import(ImportRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (req.RequestId == Guid.Empty)
                return V2Results.Validation("RequestId bo'sh bo'lmasin.");
            var requestHash = req.RequestId is null ? null : ImportHash(req);
            if (req.RequestId is { } requestId
                && await ws.Db.ImportRequests.FirstOrDefaultAsync(r => r.InstallationId == caller.InstallationId && r.RequestId == requestId) is { } done)
                return done.RequestHash == requestHash
                    ? Results.Ok(System.Text.Json.JsonSerializer.Deserialize<ImportResponse>(done.ResponseJson, Api.Json))
                    : V2Results.IdConflict("Bu RequestId bilan boshqa import allaqachon bajarilgan.");
            if (req.Month is < 1 or > 12 || req.Year is < 2000 or > 2100)
                return V2Results.Validation("Oy noto'g'ri.");
            if (req.Rows is null || req.Rows.Count == 0 || req.Rows.Count > MaxImportRows)
                return V2Results.Validation($"Qatorlar 1–{MaxImportRows} bo'lsin.");

            var engine = ws.NewEngine();
            var key = new Domain.MonthKey(req.Year, req.Month);
            var period = req.EmployeesOnly ? null : ws.FindPeriod(key);
            if (period is null && !req.EmployeesOnly)
            {
                period = engine.CreatePeriod(key, [], ws.Periods); // R5; qatorlar — faqat fayldagilar
                ws.AddPeriod(period);
            }
            period?.EnsureOpen();

            // B4 (2d, 2d-2, TZ 5.7) moslash: 1) qatorda tabel bo'lsa va bazada shu tabelli xodim yagona — o'sha (ism farqi —
            // ogohlantirish); 2) aks holda ism: yagona, yoki bir nechtadan faoli bitta — o'sha; bir nechta — noaniq, o'tkaziladi.
            // Takror: bitta xodimga ikkinchi qator (yoki tabelsiz yangi qator ismi shu fayldagi yangi bilan bir xil) — o'tkaziladi.
            // Excel (TZ 5.8) tabelsiz — desktop qatorlari TabelNo'siz keladi, ko'rib chiqish (V2ImportViewModel.Match) ism qoidasi bilan bir xil.
            // X (0.3.5): ism kaliti — Domain.NameMatch.Key (kirill↔lotin, apostrof turlari, ye/e, iy/i, so'z tartibi): terminaldan kelgan
            // lotin ism va Excel'dagi kirill ism bitta xodim (aks holda har import yangi xodim yaratardi — bir odam ikki qator).
            var byName = ws.Staff.GroupBy(e => Domain.NameMatch.Key(e.FullName)).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var byTabel = ws.Staff.GroupBy(e => e.TabelNo).ToDictionary(g => g.Key, g => g.ToList());
            var used = new HashSet<Guid>();
            var newNames = new HashSet<string>(StringComparer.Ordinal); // NameMatch kalitlari
            var usedTabels = ws.Staff.Select(e => e.TabelNo).Concat(ws.RetiredTabels).ToHashSet(); // H1: o'chirilganlarniki ham band
            int created = 0, updated = 0, written = 0, skipped = 0;
            var warnings = new List<string>();

            for (var i = 0; i < req.Rows.Count; i++)
            {
                var row = req.Rows[i];
                var name = row.FullName?.Trim() ?? "";
                if (name.Length == 0 || !V2Limits.IsMoney(row.MonthlySalary) || !V2Limits.IsMoney(row.DailyRate) || !V2Limits.IsMoney(row.Advance)
                    || !Domain.PayrollMath.IsValidDaysWorked(row.DaysWorked))
                {
                    skipped++;
                    warnings.Add($"{i + 1}-qator: noto'g'ri ma'lumot — o'tkazildi ({(name.Length == 0 ? "ism yo'q" : name)}).");
                    continue;
                }

                var fileTabel = int.TryParse(row.TabelNo?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ft)
                                && ft > 0 ? ft : (int?)null;
                List<Domain.Employee> matches;
                string? matchNote = null; // takror bo'lmasa qo'shiladi
                if (fileTabel is { } tabelNo && byTabel.GetValueOrDefault(tabelNo) is [var byTabelNo])
                {
                    matches = [byTabelNo];
                    if (!Domain.NameMatch.Same(byTabelNo.FullName, name))
                        matchNote = $"{i + 1}-qator: tabel {tabelNo} — fayldagi ism «{name}», bazada «{byTabelNo.FullName}»; tabel bo'yicha bog'landi.";
                }
                else
                {
                    matches = byName.GetValueOrDefault(Domain.NameMatch.Key(name)) ?? [];
                    if (matches.Count > 1 && matches.Count(e => e.IsActive) == 1)
                        matches = [matches.Single(e => e.IsActive)];
                    if (matches.Count > 1)
                    {
                        skipped++;
                        warnings.Add($"{i + 1}-qator: «{name}» ismli xodim {matches.Count} ta — qaysi biri noaniq, o'tkazildi.");
                        continue;
                    }
                    if (fileTabel is { } missing && matches.Count == 1)
                        matchNote = $"{i + 1}-qator: tabel {missing} topilmadi — «{name}» ism bo'yicha bog'landi.";
                }
                if (matches.Count == 1 ? !used.Add(matches[0].Id) : fileTabel is null && newNames.Contains(Domain.NameMatch.Key(name)))
                {
                    skipped++;
                    warnings.Add($"{i + 1}-qator: «{name}» faylda takror — o'tkazildi.");
                    continue;
                }
                if (matchNote is not null)
                    warnings.Add(matchNote);

                // B4 (2d) + R9.3: o'tgan oy importi mavjud xodim KARTASINI o'zgartirmaydi (eski oy fayli joriy oklad/stavkani buzmasin) —
                // oklad/stavka faqat shu oy qatoriga; joriy yoki keyingi oy importi — qatordagi tahrir kabi (karta va keyingi ochiq oylar,
                // qator yozilgach). Tarmoqni faqat «faqat xodimlar» rejimi (va yangi xodim) yozadi.
                var cardEditable = req.EmployeesOnly || matches.Count == 0;
                if (matches.SingleOrDefault() is { } employee)
                {
                    if (req.EmployeesOnly)
                    {
                        var before = (employee.MonthlySalary, employee.DailyRate);
                        engine.SetEmployeeSalary(employee, row.MonthlySalary);
                        if (row.DailyRate != employee.DailyRate)
                            engine.SetEmployeeDailyRate(employee, row.DailyRate);
                        if (before != (employee.MonthlySalary, employee.DailyRate))
                            updated++;
                    }
                }
                else
                {
                    // 0.3.4: fayldagi bo'sh raqam — o'zi; aks holda Xodimlar bilan bir qoida (1..999 999 dagi eng kattasi + 1). Oraliq
                    // tugasa — butun import xato (hech narsa saqlanmaydi), qatorni tabelsiz yaratib bo'lmaydi.
                    int? tabel = fileTabel is { } t && !usedTabels.Contains(t) ? t : ws.NextTabelNo();
                    if (tabel is null)
                        return V2Results.Validation($"{i + 1}-qator: «{name}» — {PayrollWorkspace.AutoTabelExhausted}");
                    employee = engine.CreateEmployee(name, row.MonthlySalary, row.DailyRate);
                    employee.TabelNo = tabel.Value;
                    usedTabels.Add(employee.TabelNo);
                    ws.AddEmployee(employee);
                    byTabel[employee.TabelNo] = [employee]; // shu fayldagi keyingi qator shu tabel bilan — takror
                    used.Add(employee.Id);
                    newNames.Add(Domain.NameMatch.Key(name));
                    created++;
                }

                if (!string.IsNullOrWhiteSpace(row.BranchName))
                {
                    if (ws.Branches.FirstOrDefault(b => Domain.NameComparer.Instance.Equals(b.Name, row.BranchName.Trim())) is { } branch)
                    {
                        if (cardEditable)
                            engine.SetEmployeeBranch(employee, branch, ws.Periods, b => ws.FindBranch(b)?.Name);
                        else if (employee.BranchId != branch.Id)
                            warnings.Add($"{i + 1}-qator: «{branch.Name}» tarmog'i kartaga yozilmadi — oy importi xodim tarmog'ini o'zgartirmaydi.");
                    }
                    else
                        warnings.Add($"{i + 1}-qator: «{row.BranchName.Trim()}» tarmog'i topilmadi — tarmoqsiz.");
                }

                if (period is null)
                    continue; // faqat xodimlar

                var line = period.FindLine(employee.Id) ?? engine.AddLine(period, employee);
                if (line.MonthlySalary != row.MonthlySalary)
                    engine.Log("PayrollLine", line.Id, "MonthlySalary", Domain.NumberText.Money(line.MonthlySalary), Domain.NumberText.Money(row.MonthlySalary), "Excel'dan");
                if (line.DailyRate != row.DailyRate)
                    engine.Log("PayrollLine", line.Id, "DailyRate", Domain.NumberText.Money(line.DailyRate), Domain.NumberText.Money(row.DailyRate), "Excel'dan");
                line.MonthlySalary = row.MonthlySalary;
                line.DailyRate = row.DailyRate;
                engine.SetDaysWorked(period, line, row.DaysWorked, "Excel'dan");
                if (!string.IsNullOrWhiteSpace(row.Note))
                    engine.SetNote(period, line, row.Note.Length > MaxNoteLength ? row.Note[..MaxNoteLength] : row.Note);
                ApplyExcelAdvance(ws, engine, period, line, row.Advance);
                if (!cardEditable && engine.CardFollowsImportedLine(period, line, employee, ws.Periods))
                    updated++; // R9.3: joriy/keyingi oy — karta va keyingi ochiq oylar
                written++;
            }

            if (period is not null)
                CheckSums(period);
            var response = new ImportResponse(created, updated, written, skipped, warnings);
            if (req.RequestId is { } newRequestId)
            {
                await ws.Db.ImportRequests
                    .Where(r => r.InstallationId == caller.InstallationId && r.CreatedAt < ws.Now.AddDays(-ImportRequestRecord.RetentionDays))
                    .ExecuteDeleteAsync();
                ws.Db.ImportRequests.Add(new ImportRequestRecord
                {
                    InstallationId = caller.InstallationId,
                    RequestId = newRequestId,
                    RequestHash = requestHash!,
                    ResponseJson = System.Text.Json.JsonSerializer.Serialize(response, Api.Json),
                    CreatedAt = ws.Now,
                });
            }
            await ws.SaveAsync(engine, caller, period?.Id);
            if (period is not null)
                sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            if (created + updated > 0)
                sync.Nudge(caller.InstallationId, SyncTopic.Employees);
            return Results.Ok(response);
        });

    /// <summary>Excel importi yozgan avans izohi (desktop ko'rsatishda tarjima qiladi — Localization).</summary>
    public const string ExcelAdvanceNote = "Excel'dan";

    /// <summary>
    /// H2: fayldagi avans — qatorning «Excel'dan» avansi (naqd, oyning 1-kuni, izohi <see cref="ExcelAdvanceNote"/>): bor bo'lsa summasi
    /// fayldagiga almashtiriladi (audit eski→yangi), fayldagi 0 — o'chiriladi (audit), yo'q bo'lsa — qo'shiladi. Avvalgi importlar takrorlagan
    /// (bir nechta) «Excel'dan» avanslari bittaga yig'iladi — fayl bir qator uchun bitta summa beradi. Qo'lda kiritilgan avanslarga tegilmaydi.
    /// </summary>
    private static void ApplyExcelAdvance(PayrollWorkspace ws, Domain.PayrollEngine engine, Domain.PayrollPeriod period, Domain.PayrollLine line, long amount)
    {
        var imported = line.Advances
            .Where(a => a.Kind == Domain.AdvanceKind.Cash && a.Date == period.Key.FirstDay && a.Note == ExcelAdvanceNote)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToList();
        var keep = amount > 0 ? imported.FirstOrDefault() : null;
        foreach (var advance in imported.Where(a => a != keep))
        {
            engine.RemoveAdvance(period, line, advance);
            ws.Db.Advances.Remove(advance);
        }
        if (keep is not null)
            engine.SetAdvanceAmount(period, keep, amount, ExcelAdvanceNote);
        else if (amount > 0)
            engine.AddAdvance(period, line, period.Key.FirstDay, amount, ExcelAdvanceNote);
    }

    /// <summary>So'rov mazmuni (RequestId'siz) — SHA-256 hex.</summary>
    private static string ImportHash(ImportRequest req) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(req with { RequestId = null }, Api.Json)));
}
