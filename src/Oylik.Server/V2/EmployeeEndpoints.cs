using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// docs/api-v2.md §4: xodimlar (3.1, 5.4), yuz, tarmoqlar (3.9), jadvallar (5.10, H1–H3), biriktirish (H9), kun istisnolari (H8),
/// sozlamalar (5.6). Qoidalar Core'da; har yozuv — audit, Staff → v1 snapshot (telefon/agent), Nudge.
/// Ko'rish — Admin/Buxgalter/Rahbar; yozish — Admin/Buxgalter; sozlamalarni o'zgartirish — Admin.
/// </summary>
public static class EmployeeEndpoints
{
    /// <summary>H12 «Kelmadi» chegarasi — eski desktop bilan bir xil (1 daqiqa – 1 sutka).</summary>
    public const int MaxAbsentAfterMinutes = 24 * 60;

    public const int MaxNameLength = 100;

    public static void Map(WebApplication app)
    {
        var readers = PayrollEndpoints.Readers;
        var writers = PayrollEndpoints.Writers;

        app.MapGet(ApiV2.Routes.Employees, ListEmployees).RequireUser(readers);
        app.MapPost(ApiV2.Routes.Employees, CreateEmployee).RequireUser(writers);
        app.MapMethods(ApiV2.Routes.Employees + "/{id:guid}", ["PATCH"], UpdateEmployee).RequireUser(writers);
        app.MapDelete(ApiV2.Routes.Employees + "/{id:guid}", DeleteEmployee).RequireUser(writers);

        app.MapGet(ApiV2.Routes.Employees + "/{id:guid}/face", GetFace).RequireUser(readers);
        app.MapPut(ApiV2.Routes.Employees + "/{id:guid}/face", PutFace).RequireUser(writers).WithBodyLimit(BodyLimits.Face);
        app.MapDelete(ApiV2.Routes.Employees + "/{id:guid}/face", DeleteFace).RequireUser(writers);

        app.MapPut(ApiV2.Routes.Employees + "/{id:guid}/schedule", AssignSchedule).RequireUser(writers);
        app.MapPut(ApiV2.Routes.Employees + "/{id:guid}/days/{date}", PutDay).RequireUser(writers);
        app.MapDelete(ApiV2.Routes.Employees + "/{id:guid}/days/{date}", DeleteDay).RequireUser(writers);

        app.MapGet(ApiV2.Routes.Branches, ListBranches).RequireUser(readers);
        app.MapPost(ApiV2.Routes.Branches, CreateBranch).RequireUser(writers);
        app.MapMethods(ApiV2.Routes.Branches + "/{id:guid}", ["PATCH"], UpdateBranch).RequireUser(writers);
        app.MapDelete(ApiV2.Routes.Branches + "/{id:guid}", DeleteBranch).RequireUser(writers);

        app.MapGet(ApiV2.Routes.Schedules, ListSchedules).RequireUser(readers);
        app.MapPost(ApiV2.Routes.Schedules, CreateSchedule).RequireUser(writers);
        app.MapMethods(ApiV2.Routes.Schedules + "/{id:guid}", ["PATCH"], UpdateSchedule).RequireUser(writers);
        app.MapDelete(ApiV2.Routes.Schedules + "/{id:guid}", DeleteSchedule).RequireUser(writers);

        app.MapGet(ApiV2.Routes.Settings, GetSettings).RequireUser(readers);
        app.MapPut(ApiV2.Routes.Settings, PutSettings).RequireUser(UserRole.Admin);
    }

    // ---------- Umumiy ----------

    private static async Task<IResult> RunAsync(HttpContext http, PayrollWorkspace ws, bool write, Func<V2Caller, Task<IResult>> action)
    {
        var caller = V2Caller.Get(http);
        using var lease = write ? await http.RequestServices.GetRequiredService<PayrollGate>().EnterAsync(caller.InstallationId) : null;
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

    /// <summary>Saqlash + turtkilar: xodim/jadval o'zgarsa ochiq oylar (H10) ham yangilanadi.</summary>
    private static async Task SaveAsync(PayrollWorkspace ws, Domain.PayrollEngine engine, V2Caller caller, SyncNotifier sync, SyncTopic topic,
        IEnumerable<Guid>? touched = null)
    {
        var employeesChanged = await ws.SaveAsync(engine, caller, touchedEmployees: touched);
        sync.Nudge(caller.InstallationId, topic);
        if (employeesChanged && topic != SyncTopic.Employees)
            sync.Nudge(caller.InstallationId, SyncTopic.Employees);
        foreach (var p in ws.Periods.Where(p => !p.IsClosed))
            sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: p.Id);
    }

    private static IResult EmployeeNotFound() => V2Results.NotFound("Xodim topilmadi.");

    private static bool ValidName(string? name) => name?.Trim() is { Length: > 0 and <= MaxNameLength };

    private static string? TabelText(int tabel) => tabel > 0 ? tabel.ToString(CultureInfo.InvariantCulture) : null;

    // ---------- Xodimlar ----------

    public static EmployeeV2Dto ToDto(PayrollWorkspace ws, Domain.Employee e, ISet<Guid> faces, ISet<Guid> withEvents)
    {
        var assignment = ws.ContextFor(e.Id).AssignmentOn(ws.Today);
        return new EmployeeV2Dto(e.Id, e.FullName, TabelText(e.TabelNo), e.Note, e.IsActive, e.BranchId, PayrollEndpoints.ModeOf(e.PayMode),
            e.MonthlySalary, e.DailyRate, assignment?.ScheduleId, assignment?.EffectiveFrom, faces.Contains(e.Id),
            Domain.PayrollEngine.EmployeeHasHistory(ws.Periods, e.Id, withEvents.Contains(e.Id)), e.UpdatedAt, ws.Db.RowVersionOf(e),
            e.DailyRateIsManual);
    }

    private static async Task<(HashSet<Guid> Faces, HashSet<Guid> WithEvents)> MarksAsync(PayrollWorkspace ws, IReadOnlyCollection<Guid>? only = null)
    {
        var id = ws.InstallationId;
        var faces = ws.Db.EmployeeFaces.Where(f => f.InstallationId == id);
        var events = ws.Db.Events.Where(e => e.InstallationId == id);
        if (only is not null)
        {
            faces = faces.Where(f => only.Contains(f.EmployeeId));
            events = events.Where(e => only.Contains(e.EmployeeId));
        }
        return ((await faces.Select(f => f.EmployeeId).ToListAsync()).ToHashSet(),
            (await events.Select(e => e.EmployeeId).Distinct().ToListAsync()).ToHashSet());
    }

    private static async Task<EmployeeV2Dto> DtoAsync(PayrollWorkspace ws, Domain.Employee e)
    {
        var (faces, events) = await MarksAsync(ws, [e.Id]);
        return ToDto(ws, e, faces, events);
    }

    private static Task<IResult> ListEmployees(bool? includeInactive, HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, async _ =>
    {
        var (faces, events) = await MarksAsync(ws);
        return Results.Ok(ws.Staff.Where(e => includeInactive == true || e.IsActive)
            .OrderBy(e => e.FullName, Domain.NameComparer.Instance)
            .Select(e => ToDto(ws, e, faces, events)).ToList());
    });

    /// <summary>
    /// Tabel: berilgan (raqam, band emas) yoki keyingisi — <see cref="PayrollWorkspace.NextTabelNo"/> (1..999 999 dagi eng kattasi + 1, Excel importi bilan bir qoida).
    /// 0.3.4: B'da hamma narsa serverda — kompyuter (sayt) diapazoni ishlatilmaydi (har desktop JOIN yangi sayt olardi va yangi xodim
    /// 1000001 bo'lardi); oraliqdan tashqaridagi (eski sayt) raqamlar hisobga olinmaydi.
    /// </summary>
    private static (int? Tabel, string? Error) Tabel(PayrollWorkspace ws, string? requested, Guid? self = null)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (!int.TryParse(requested.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var t) || t <= 0)
                return (null, "Tabel raqami musbat butun son bo'lsin.");
            if (ws.TabelTaken(t, self))
                return (null, ws.Staff.Any(e => e.TabelNo == t && e.Id != self)
                    ? $"Tabel {t} band."
                    : $"Tabel {t} o'chirilgan xodimda edi — qayta berilmaydi (terminaldan o'chirilishi bilan to'qnashmasin). Boshqa raqam kiriting.");
            return (t, null);
        }
        return ws.NextTabelNo() is { } next ? (next, null) : (null, PayrollWorkspace.AutoTabelExhausted);
    }

    /// <summary>3.1: yangi xodim — barcha ochiq oylarga ham (kun 0 dan).</summary>
    private static Task<IResult> CreateEmployee(CreateEmployeeRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (!ValidName(req.FullName))
                return V2Results.Validation("Ism noto'g'ri (1–100 belgi).");
            if (req.Note is { Length: > MaxNameLength })
                return V2Results.Validation("Izoh 100 belgidan oshmasin.");
            if (req.BranchId is { } b && b != Guid.Empty && ws.FindBranch(b) is null)
                return V2Results.Validation("Tarmoq topilmadi.");
            V2Limits.Money(req.MonthlySalary, "Oklad");
            V2Limits.Money(req.DailyRate, "Kunlik stavka");
            var (tabel, error) = Tabel(ws, req.TabelNo);
            if (error is not null)
                return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, error);

            var engine = ws.NewEngine();
            var employee = engine.CreateEmployee(req.FullName, req.MonthlySalary, req.DailyRate > 0 ? req.DailyRate : null, req.Note);
            employee.TabelNo = tabel!.Value;
            employee.BranchId = ws.FindBranch(req.BranchId)?.Id;
            if (req.CalcMode == CalcMode.Schedule)
                employee.PayMode = Domain.PayMode.Schedule;
            ws.AddEmployee(employee);
            foreach (var period in ws.Periods.Where(p => !p.IsClosed))
                engine.AddLine(period, employee);
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Employees);
            return Results.Ok(await DtoAsync(ws, employee));
        });

    /// <summary>
    /// Karta: ism, izoh, tarmoq (ochiq oy qatorlari ham), faollik (faol bo'lsa ochiq oyga qator), hisob usuli, oklad/stavka — 0.3.4: karta
    /// va BARCHA ochiq oylardagi qatorlar (R9 qatordagi tahrir kabi; yopiq oylar o'zgarmaydi).
    /// </summary>
    private static Task<IResult> UpdateEmployee(Guid id, UpdateEmployeeRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.Staff.FirstOrDefault(e => e.Id == id) is not { } employee)
                return EmployeeNotFound();
            if (ws.Db.RowVersionOf(employee) != req.RowVersion)
                return V2Results.Conflict(await DtoAsync(ws, employee));
            if (req.FullName is not null && !ValidName(req.FullName))
                return V2Results.Validation("Ism noto'g'ri (1–100 belgi).");
            V2Limits.Money(req.MonthlySalary, "Oklad");
            V2Limits.Money(req.DailyRate, "Kunlik stavka");
            if (req.Note is { Length: > MaxNameLength })
                return V2Results.Validation("Izoh 100 belgidan oshmasin.");
            if (req.BranchId is { } b && b != Guid.Empty && ws.FindBranch(b) is null)
                return V2Results.Validation("Tarmoq topilmadi.");
            if (req.CalcMode is { } m && !Enum.IsDefined(m))
                return V2Results.Validation("Hisob usuli noto'g'ri.");

            var engine = ws.NewEngine();
            if (req.FullName is not null)
                engine.RenameEmployee(employee, req.FullName);
            if (req.Note is not null)
            {
                var note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
                if (note != employee.Note)
                {
                    engine.Log("Employee", employee.Id, "Note", employee.Note, note);
                    employee.Note = note;
                    employee.UpdatedAt = ws.Now;
                }
            }
            if (req.TabelNo is not null && req.TabelNo.Trim() != TabelText(employee.TabelNo))
            {
                var (tabel, error) = Tabel(ws, req.TabelNo, employee.Id);
                if (error is not null || tabel is null)
                    return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, error ?? "Tabel raqami kerak.");
                engine.Log("Employee", employee.Id, "TabelNo", TabelText(employee.TabelNo), TabelText(tabel.Value));
                employee.TabelNo = tabel.Value;
                employee.UpdatedAt = ws.Now;
            }
            if (req.BranchId is { } branchId)
                engine.SetEmployeeBranch(employee, branchId == Guid.Empty ? null : ws.FindBranch(branchId), ws.Periods, x => ws.FindBranch(x)?.Name);
            if (req.CalcMode is { } mode)
                engine.SetPayMode(employee, mode == CalcMode.Schedule ? Domain.PayMode.Schedule : Domain.PayMode.Daily, ws.Periods);
            if (req.MonthlySalary is { } salary)
                engine.SetEmployeeSalary(employee, salary, ws.Periods); // 0.3.4: karta + ochiq oylardagi qatorlar (R9 kabi)
            if (req.DailyRate is { } rate)
            {
                if (rate == 0 && employee.DailyRateIsManual)
                {
                    // 0 — avtomatik (Oklad ÷ kunlar): karta va ochiq oylardagi qatorlar (eski «↺» kabi); yopiq oylar o'zgarmaydi
                    var open = ws.Periods.Where(p => !p.IsClosed).Select(p => (Period: p, Line: p.FindLine(employee.Id))).Where(x => x.Line is not null).ToList();
                    if (open.Count == 0)
                    {
                        employee.ResetDailyRateToAuto(ws.Settings.DaysInMonth);
                        engine.Log("Employee", employee.Id, "DailyRateIsManual", "true", "false");
                        employee.UpdatedAt = ws.Now;
                    }
                    foreach (var (period, line) in open)
                        engine.ResetDailyRate(period, line!, employee);
                }
                else if (rate > 0)
                    engine.SetEmployeeDailyRate(employee, rate, ws.Periods);
            }
            if (req.IsActive is { } active)
            {
                engine.SetEmployeeActive(employee, active);
                if (active)
                    foreach (var period in ws.Periods.Where(p => !p.IsClosed && p.FindLine(employee.Id) is null))
                        engine.AddLine(period, employee);
            }
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Employees);
            return Results.Ok(await DtoAsync(ws, employee));
        });

    /// <summary>5.4: tarixli xodim o'chirilmaydi (409 EMPLOYEE_HAS_HISTORY — nofaol qilinadi); tarixsiz — ochiq oydagi bo'sh qatorlari bilan.</summary>
    private static Task<IResult> DeleteEmployee(Guid id, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.Staff.FirstOrDefault(e => e.Id == id) is not { } employee)
                return EmployeeNotFound();
            var hasEvents = await ws.Db.Events.AnyAsync(e => e.InstallationId == caller.InstallationId && e.EmployeeId == id);
            if (Domain.PayrollEngine.EmployeeHasHistory(ws.Periods, id, hasEvents))
                throw new Domain.DomainException(Domain.DomainError.EmployeeHasHistory,
                    "Xodimning tarixi bor (oylik, avans yoki davomat) — faqat nofaol qilish mumkin.");
            var engine = ws.NewEngine();
            foreach (var period in ws.Periods.Where(p => !p.IsClosed))
                if (period.FindLine(id) is { } line)
                {
                    engine.RemoveLine(period, line);
                    ws.Db.Lines.Remove(line);
                }
            engine.Log("Employee", id, "Deleted", employee.FullName, null);
            ws.RemoveEmployee(employee);
            if (await ws.Db.EmployeeFaces.FirstOrDefaultAsync(f => f.InstallationId == caller.InstallationId && f.EmployeeId == id) is { } face)
                ws.Db.EmployeeFaces.Remove(face);
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Employees, [id]);
            return Results.NoContent();
        });

    // ---------- Yuz (server → agent → terminallar; terminal buyrug'i — B1.5) ----------

    private static async Task<IResult> GetFace(Guid id, HttpContext http, ServerDb db)
    {
        var caller = V2Caller.Get(http);
        var face = await db.EmployeeFaces.AsNoTracking().FirstOrDefaultAsync(f => f.InstallationId == caller.InstallationId && f.EmployeeId == id);
        return face is null ? V2Results.NotFound("Yuz rasmi yo'q.") : Results.File(face.Jpeg, "image/jpeg");
    }

    /// <summary>Tana — JPEG (image/jpeg, 1 MB gacha).</summary>
    private static async Task<IResult> PutFace(Guid id, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        if (!await db.Staff.AnyAsync(e => EF.Property<Guid>(e, ServerDb.InstallationColumn) == caller.InstallationId && e.Id == id))
            return EmployeeNotFound();
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer);
        var jpeg = buffer.ToArray();
        if (jpeg.Length > TerminalEndpoints.MaxBlobBytes || !TerminalEndpoints.IsJpeg(jpeg))
            return V2Results.Validation("Rasm (JPEG, 1 MB gacha) kerak.");
        var now = clock.GetUtcNow();
        await TerminalEndpoints.UpsertFaceAsync(db, caller.InstallationId, id, jpeg, now);
        V2Audit.Add(db, caller, now, "Employee", id, "Face", null, $"{jpeg.Length} bayt", employeeId: id);
        await db.SaveChangesAsync();
        sync.Nudge(caller.InstallationId, SyncTopic.Employees);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteFace(Guid id, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        if (await db.EmployeeFaces.FirstOrDefaultAsync(f => f.InstallationId == caller.InstallationId && f.EmployeeId == id) is { } face)
        {
            db.EmployeeFaces.Remove(face);
            V2Audit.Add(db, caller, clock.GetUtcNow(), "Employee", id, "Face", "bor", null, employeeId: id);
            await db.SaveChangesAsync();
            sync.Nudge(caller.InstallationId, SyncTopic.Employees);
        }
        return Results.NoContent();
    }

    // ---------- Jadval biriktirish (H9, H13.5) va kun istisnolari (H2, H8) ----------

    /// <summary>Shu sanadan; o'sha sanadagi oldingi yozuv almashtiriladi. <c>scheduleId</c> null — jadvaldan chiqarish.</summary>
    private static Task<IResult> AssignSchedule(Guid id, AssignScheduleRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.Staff.FirstOrDefault(e => e.Id == id) is not { } employee)
                return EmployeeNotFound();
            Domain.WorkSchedule? schedule = null;
            if (req.ScheduleId is { } sid && !ws.Schedules.TryGetValue(sid, out schedule))
                return V2Results.Validation("Jadval topilmadi.");
            var engine = ws.NewEngine();
            foreach (var same in ws.Assignments.Where(a => a.EmployeeId == id && a.EffectiveFrom == req.FromDate).ToList())
                ws.Remove(same);
            ws.Add(engine.AssignSchedule(employee, schedule, req.FirstWorkDay, req.FromDate));
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Schedules);
            return Results.Ok(await DtoAsync(ws, employee));
        });

    private static bool TryDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryTime(string? text, out TimeOnly time)
    {
        time = default;
        return text is not null && TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    /// <summary>Dam / boshqa smena (istisno) yoki sababli kun (to'lanadigan/yo'q). Izoh majburiy. O'sha turdagi eski yozuv almashtiriladi.</summary>
    private static Task<IResult> PutDay(Guid id, string date, DayOverrideRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (!TryDate(date, out var day))
                return V2Results.Validation("Sana yyyy-MM-dd bo'lsin.");
            if (ws.Staff.FirstOrDefault(e => e.Id == id) is not { } employee)
                return EmployeeNotFound();
            var engine = ws.NewEngine();
            switch (req.Kind)
            {
                case DayOverrideKind.Off:
                case DayOverrideKind.Shift:
                    TimeOnly start = default;
                    if (req.Kind == DayOverrideKind.Shift && !TryTime(req.Start, out start))
                        return V2Results.Validation("Boshlanish vaqti HH:mm bo'lsin.");
                    var o = engine.SetOverride(employee, day, req.Kind == DayOverrideKind.Off,
                        req.Kind == DayOverrideKind.Shift ? start : null, req.DurationMinutes,
                        req.Kind == DayOverrideKind.Shift ? req.BreakMinutes : null, req.Note); // B4 (2b): null — shablon tanaffusi (H13.3)
                    foreach (var old in ws.Overrides.Where(x => x.EmployeeId == id && x.Date == day).ToList())
                        ws.Remove(old);
                    ws.Add(o);
                    employee.UpdatedAt = ws.Now;
                    break;
                case DayOverrideKind.Excused:
                    var x = engine.SetExcused(employee, day, req.Paid ? Domain.ExcusedKind.Paid : Domain.ExcusedKind.Unpaid, req.Note);
                    foreach (var old in ws.Excused.Where(e => e.EmployeeId == id && e.Date == day).ToList())
                        ws.Remove(old);
                    ws.Add(x);
                    break;
                default:
                    return V2Results.Validation("Tur noto'g'ri.");
            }
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Schedules);
            return Results.NoContent();
        });

    /// <summary>Kun istisnosi va sababli belgisini olib tashlash; izoh (<c>?note=</c>) majburiy.</summary>
    private static Task<IResult> DeleteDay(Guid id, string date, string? note, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (!TryDate(date, out var day))
                return V2Results.Validation("Sana yyyy-MM-dd bo'lsin.");
            if (ws.Staff.FirstOrDefault(e => e.Id == id) is not { } employee)
                return EmployeeNotFound();
            var engine = ws.NewEngine();
            var any = false;
            foreach (var o in ws.Overrides.Where(x => x.EmployeeId == id && x.Date == day).ToList())
            {
                engine.RemoveOverride(employee, o, note);
                ws.Remove(o);
                employee.UpdatedAt = ws.Now;
                any = true;
            }
            foreach (var x in ws.Excused.Where(e => e.EmployeeId == id && e.Date == day).ToList())
            {
                engine.RemoveExcused(employee, x, note);
                ws.Remove(x);
                any = true;
            }
            if (!any)
                return V2Results.NotFound("Bu kunda istisno yo'q.");
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Schedules);
            return Results.NoContent();
        });

    // ---------- Tarmoqlar (3.9) ----------

    private static Task<IResult> ListBranches(HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, _ =>
        Task.FromResult(Results.Ok(ws.Branches.OrderBy(b => b.SortOrder).ThenBy(b => b.Name, Domain.NameComparer.Instance)
            .Select(b => PayrollEndpoints.ToDto(ws.Db, b)).ToList())));

    private static Task<IResult> CreateBranch(CreateBranchRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (!ValidName(req.Name))
                return V2Results.Validation("Nom noto'g'ri.");
            if (ws.Branches.Any(b => Domain.NameComparer.Instance.Equals(b.Name, req.Name.Trim())))
                return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, "Bu nom band.");
            var engine = ws.NewEngine();
            var branch = engine.CreateBranch(req.Name, ws.Branches.Select(b => b.SortOrder).DefaultIfEmpty(0).Max() + 1);
            ws.AddBranch(branch);
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Settings);
            return Results.Ok(PayrollEndpoints.ToDto(ws.Db, branch));
        });

    private static Task<IResult> UpdateBranch(Guid id, UpdateBranchRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindBranch(id) is not { } branch)
                return V2Results.NotFound("Tarmoq topilmadi.");
            if (ws.Db.RowVersionOf(branch) != req.RowVersion)
                return V2Results.Conflict(PayrollEndpoints.ToDto(ws.Db, branch));
            if (req.Name is not null && !ValidName(req.Name))
                return V2Results.Validation("Nom noto'g'ri.");
            if (req.Name is not null && ws.Branches.Any(b => b.Id != id && Domain.NameComparer.Instance.Equals(b.Name, req.Name.Trim())))
                return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, "Bu nom band.");
            var engine = ws.NewEngine();
            if (req.Name is not null)
                engine.RenameBranch(branch, req.Name);
            if (req.SortOrder is { } order && order != branch.SortOrder)
            {
                engine.Log("Branch", branch.Id, "SortOrder", branch.SortOrder.ToString(CultureInfo.InvariantCulture), order.ToString(CultureInfo.InvariantCulture));
                branch.SortOrder = order;
            }
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Settings);
            return Results.Ok(PayrollEndpoints.ToDto(ws.Db, branch));
        });

    // ---------- Jadvallar (5.10, H1) ----------

    /// <summary>API hafta kuni: Du=1 … Ya=7.</summary>
    private static DayOfWeek DayOf(int apiDay) => (DayOfWeek)(apiDay % 7);

    private static int ApiDay(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;

    public static ScheduleDto ToDto(PayrollWorkspace ws, Domain.WorkSchedule s) => new(
        s.Id, s.Name, s.Kind == Domain.ScheduleKind.Cycle ? ScheduleKind.Cycle : ScheduleKind.Weekly, s.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture),
        s.DurationMinutes, s.BreakMinutes,
        Enum.GetValues<DayOfWeek>().Where(s.WorksOn).Select(ApiDay).Order().ToList(),
        s.CycleWorkDays, s.CycleOffDays, ws.Assignments.Any(a => a.ScheduleId == s.Id), ws.Db.RowVersionOf(s));

    private static Domain.WorkSchedule? FromRequest(SaveScheduleRequest req, Guid id, out string? error)
    {
        error = null;
        if (!TryTime(req.Start, out var start))
        {
            error = "Boshlanish vaqti HH:mm bo'lsin.";
            return null;
        }
        if (req.WeekDays?.Any(d => d is < 1 or > 7) == true)
        {
            error = "Hafta kunlari 1–7 (Du=1).";
            return null;
        }
        var weekDays = (req.WeekDays ?? []).Aggregate(0, (mask, d) => mask | Domain.WorkSchedule.Bit(DayOf(d)));
        var s = new Domain.WorkSchedule
        {
            Id = id,
            Name = req.Name ?? "",
            Kind = req.Kind == ScheduleKind.Cycle ? Domain.ScheduleKind.Cycle : Domain.ScheduleKind.Weekly,
            WeekDays = req.Kind == ScheduleKind.Weekly ? weekDays : 0,
            CycleWorkDays = req.Kind == ScheduleKind.Cycle ? req.WorkDays : 1,
            CycleOffDays = req.Kind == ScheduleKind.Cycle ? req.OffDays : 1,
            StartTime = start,
            DurationMinutes = req.DurationMinutes,
            BreakMinutes = req.BreakMinutes,
        };
        if ((req.Name?.Trim().Length ?? 0) > MaxNameLength)
            error = "Nom 100 belgidan oshmasin.";
        return s;
    }

    private static Task<IResult> ListSchedules(HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, _ =>
        Task.FromResult(Results.Ok(ws.Schedules.Values.OrderBy(s => s.SortOrder).ThenBy(s => s.Name, Domain.NameComparer.Instance)
            .Select(s => ToDto(ws, s)).ToList())));

    /// <summary>3.9: faqat xodimi ham, oylarda qatori ham yo'q tarmoq (Core EnsureBranchUnused); aks holda 409 VALIDATION, detail = BranchInUse.</summary>
    private static Task<IResult> DeleteBranch(Guid id, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (ws.FindBranch(id) is not { } branch)
                return V2Results.NotFound("Tarmoq topilmadi.");
            if (ws.Staff.Any(e => e.BranchId == id) || ws.Periods.Any(p => p.Lines.Any(l => l.BranchId == id)))
                return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation,
                    $"«{branch.Name}» tarmog'ida xodimlar (yoki oylarda qatorlar) bor — avval xodimlarni boshqa tarmoqqa o'tkazing.",
                    nameof(Domain.DomainError.BranchInUse));
            var engine = ws.NewEngine();
            engine.EnsureBranchUnused(branch, ws.Staff, ws.Periods);
            ws.RemoveBranch(branch);
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Settings);
            return Results.NoContent();
        });

    private static Task<IResult> CreateSchedule(SaveScheduleRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (FromRequest(req, Guid.NewGuid(), out var error) is not { } schedule || error is not null)
                return V2Results.Validation(error!);
            schedule.SortOrder = ws.Schedules.Values.Select(s => s.SortOrder).DefaultIfEmpty(0).Max() + 1;
            var engine = ws.NewEngine();
            engine.CreateSchedule(schedule);
            ws.AddSchedule(schedule);
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Schedules);
            return Results.Ok(ToDto(ws, schedule));
        });

    /// <summary>Shablon o'zgarsa — ochiq oylar qayta hisoblanadi (H10), biriktirilgan xodimlarning telefon chegarasi (H14) yangilanadi.</summary>
    private static Task<IResult> UpdateSchedule(Guid id, SaveScheduleRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (!ws.Schedules.TryGetValue(id, out var schedule))
                return V2Results.NotFound("Jadval topilmadi.");
            if (ws.Db.RowVersionOf(schedule) != req.RowVersion)
                return V2Results.Conflict(ToDto(ws, schedule));
            if (FromRequest(req, id, out var error) is not { } changes || error is not null)
                return V2Results.Validation(error!);
            var engine = ws.NewEngine();
            engine.UpdateSchedule(schedule, changes);
            var users = ws.Assignments.Where(a => a.ScheduleId == id).Select(a => a.EmployeeId).Distinct().ToList();
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Schedules, users);
            return Results.Ok(ToDto(ws, schedule));
        });

    private static Task<IResult> DeleteSchedule(Guid id, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            if (!ws.Schedules.TryGetValue(id, out var schedule))
                return V2Results.NotFound("Jadval topilmadi.");
            var engine = ws.NewEngine();
            engine.EnsureScheduleUnused(schedule, ws.Assignments);
            ws.RemoveSchedule(schedule);
            await SaveAsync(ws, engine, caller, sync, SyncTopic.Schedules);
            return Results.NoContent();
        });

    // ---------- Sozlamalar (5.6) ----------

    public static SettingsDto ToDto(PayrollWorkspace ws) => new(ws.SettingsRow.CompanyName, ws.SettingsRow.DaysInMonth, ws.SettingsRow.HoursPerDay,
        ws.SettingsRow.ShortInputEnabled, PaySheet.PolicyDto(ws.Settings), ws.Db.RowVersionOf(ws.SettingsRow));

    private static Task<IResult> GetSettings(HttpContext http, PayrollWorkspace ws) => RunAsync(http, ws, write: false, async caller =>
    {
        if (ws.Db.Entry(ws.SettingsRow).State == EntityState.Added)
            await ws.Db.SaveChangesAsync(); // B1 dan oldingi o'rnatma — qator yaratildi
        return Results.Ok(ToDto(ws));
    });

    /// <summary>
    /// Desktop bilan bir xil: faqat sozlama yoziladi (kunlik stavkalar qayta hisoblanmaydi — keyingi oklad o'zgarishida R1).
    /// Siyosat (H5, H7) — ochiq oylar jadvalli qatorlari qayta hisoblanadi (H10), yopiqlari muzlagan.
    /// </summary>
    private static Task<IResult> PutSettings(UpdateSettingsRequest req, HttpContext http, PayrollWorkspace ws, SyncNotifier sync) =>
        RunAsync(http, ws, write: true, async caller =>
        {
            var row = ws.SettingsRow;
            if (ws.Db.Entry(row).State != EntityState.Added && ws.Db.RowVersionOf(row) != req.RowVersion)
                return V2Results.Conflict(ToDto(ws));
            if (req.CompanyName is { Length: > 200 })
                return V2Results.Validation("Korxona nomi 200 belgidan oshmasin.");
            if (req.DaysInMonth is < 1 or > 31 || req.HoursPerDay is < 1 or > 24)
                return V2Results.Validation("Kunlar 1–31, soatlar 1–24.");
            if (req.Policy is { } p && (p.GraceMinutes is < 0 or > Domain.ScheduleCalculator.MaxGraceMinutes || !Enum.IsDefined(p.OvertimeMode)
                                        || p.OvertimeCoefficient is { } k && !V2Limits.IsCoefficient(k)
                                        || p.OvertimeHourlyRate is { } h && !V2Limits.IsMoney(h)))
                return V2Results.Validation("Siyosat noto'g'ri.");
            if (req.Policy is { } h12 && (h12.GreenPercent ?? row.GreenPercent) is var green && (h12.YellowPercent ?? row.YellowPercent) is var yellow
                && (green is < 1 or > 100 || yellow < 0 || yellow >= green))
                return V2Results.Validation("Rang chegaralari: 0 ≤ sariq < yashil ≤ 100 %.");
            if (req.Policy?.AbsentAfterMinutes is < 1 or > MaxAbsentAfterMinutes)
                return V2Results.Validation($"«Kelmadi» chegarasi 1–{MaxAbsentAfterMinutes} daqiqa.");

            var engine = ws.NewEngine();
            void Set<T>(string field, T current, T? value, Action<T> apply) where T : struct
            {
                if (value is not { } v || EqualityComparer<T>.Default.Equals(v, current))
                    return;
                engine.Log("Settings", caller.InstallationId, field, Convert.ToString(current, CultureInfo.InvariantCulture), Convert.ToString(v, CultureInfo.InvariantCulture));
                apply(v);
            }
            if (req.CompanyName is { } name && name.Trim() != row.CompanyName)
            {
                engine.Log("Settings", caller.InstallationId, "CompanyName", row.CompanyName, name.Trim());
                row.CompanyName = name.Trim();
            }
            Set("DaysInMonth", row.DaysInMonth, req.DaysInMonth, v => row.DaysInMonth = v);
            Set("HoursPerDay", row.HoursPerDay, req.HoursPerDay, v => row.HoursPerDay = v);
            Set("QuickEntry", row.ShortInputEnabled, req.QuickEntry, v => row.ShortInputEnabled = v);
            if (req.Policy is { } policy)
            {
                Set("GraceMinutes", row.LateGraceMinutes, policy.GraceMinutes, v => row.LateGraceMinutes = v);
                var (overtime, value) = policy.OvertimeMode switch
                {
                    OvertimeMode.Coefficient => (Domain.OvertimePolicy.Multiplier, policy.OvertimeCoefficient ?? 1m),
                    OvertimeMode.HourlyRate => (Domain.OvertimePolicy.FixedPerHour, (decimal)(policy.OvertimeHourlyRate ?? 0)),
                    _ => (Domain.OvertimePolicy.None, row.OvertimeValue),
                };
                Set("OvertimePolicy", row.OvertimePolicy, overtime, v => row.OvertimePolicy = v);
                Set("OvertimeValue", row.OvertimeValue, value, v => row.OvertimeValue = v);
                Set("GreenPercent", row.GreenPercent, policy.GreenPercent, v => row.GreenPercent = v);
                Set("YellowPercent", row.YellowPercent, policy.YellowPercent, v => row.YellowPercent = v);
                Set("AbsentAfterMinutes", row.AbsentAfterMinutes, policy.AbsentAfterMinutes, v => row.AbsentAfterMinutes = v);
            }
            row.UpdatedAt = ws.Now;

            ws.UseSettings(PayrollWorkspace.ToAppSettings(row)); // H10 qayta hisob yangi siyosat bilan
            await ws.SaveAsync(engine, caller);
            sync.Nudge(caller.InstallationId, SyncTopic.Settings);
            foreach (var period in ws.Periods.Where(period => !period.IsClosed))
                sync.Nudge(caller.InstallationId, SyncTopic.Payroll, id: period.Id);
            return Results.Ok(ToDto(ws));
        });
}
