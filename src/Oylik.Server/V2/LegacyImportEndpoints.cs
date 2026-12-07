using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// docs/api-v2.md §7: <c>POST /api/v2/admin/import-legacy</c> — desktop bazasini (<c>Oylik.exe --export-legacy</c>) bir martalik
/// ko'chirish, Id'lar saqlanadi. Faqat oylik bo'sh o'rnatmaga (Periods/Lines/Advances yo'q; aks holda 409 INSTALLATION_NOT_EMPTY).
/// Sozlamalar, tarmoqlar, jadvallar, biriktirishlar, kun istisnolari — eski bazadagilar bilan ALMASHTIRILADI; xodimlar Id bo'yicha
/// eski qiymatlar bilan yangilanadi (serverdagi boshqalari qoladi) + v1 nusxa; voqealar Id bo'yicha birlashtiriladi; desktop audit
/// AuditLog'ga («desktop-import»). Hisoblar, PIN'lar, yuzlar, terminallarga tegilmaydi. Hammasi bitta tranzaksiyada.
/// </summary>
public static class LegacyImportEndpoints
{
    public const string ImportLogin = "desktop-import";
    public const int SupportedSchemaVersion = 1;
    public const long MaxBodyBytes = 512L * 1024 * 1024;

    /// <summary>
    /// B4 (1f): tana parametr sifatida BOG'LANMAYDI — minimal API uni filtrlardan (autentifikatsiyadan) OLDIN o'qirdi: anonim ham 512 MB
    /// yuklab, JSON'ni tahlil qildirardi. Tana handler ichida, Admin tekshiruvidan keyin o'qiladi; katta limit ham faqat shunda yoqiladi.
    /// </summary>
    public static void Map(WebApplication app) =>
        app.MapPost(ApiV2.Routes.ImportLegacy, ImportAsync).RequireUser(UserRole.Admin).WithHandlerBodyLimit();

    /// <summary>Admin tasdiqlangach: tana limiti <see cref="MaxBodyBytes"/> gacha oshiriladi va eksport o'qiladi.</summary>
    private static async Task<LegacyExportDto?> ReadBodyAsync(HttpContext http)
    {
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBodyBytes;
        if (http.Request.ContentLength > MaxBodyBytes)
            throw new BadHttpRequestException("Eksport juda katta.", StatusCodes.Status413PayloadTooLarge);
        try
        {
            var body = new RequestBodyLimit.LimitedStream(http.Request.Body, MaxBodyBytes);
            return await JsonSerializer.DeserializeAsync<LegacyExportDto>(body, Api.Json, http.RequestAborted);
        }
        catch (JsonException ex)
        {
            throw new BadData($"Eksport fayli o'qilmadi: {ex.Message}");
        }
    }

    private sealed class BadData(string message) : Exception(message);

    /// <summary>Faqat testlar ro'yxatdan o'tkazadi: tranzaksiya oxiridagi (ikkinchi) saqlashdan oldin chaqiriladi — xato kiritish uchun.</summary>
    public sealed class Probe
    {
        public Func<Task>? BeforeFinalSave { get; set; }
    }

    private static List<T> Table<T>(LegacyExportDto dto, string name)
    {
        if (!dto.Tables.TryGetValue(name, out var json))
            throw new BadData($"Jadval yo'q: {name}");
        try
        {
            return json.Deserialize<List<T>>(Api.Json) ?? [];
        }
        catch (JsonException ex)
        {
            throw new BadData($"{name}: {ex.Message}");
        }
    }

    private static int Rows(LegacyExportDto dto, string name) =>
        dto.Tables.TryGetValue(name, out var json) && json.ValueKind == JsonValueKind.Array ? json.GetArrayLength() : 0;

    private static async Task<IResult> ImportAsync(HttpContext http, ServerDb db, PayrollWorkspace ws, PayrollGate payrollGate,
        WriteGate writeGate, TimeProvider clock, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        LegacyExportDto? dto;
        try
        {
            dto = await ReadBodyAsync(http);
        }
        catch (BadData ex)
        {
            return V2Results.Validation(ex.Message);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return V2Results.Problem(StatusCodes.Status413PayloadTooLarge, ProblemCodes.Validation,
                $"Eksport {MaxBodyBytes / 1024 / 1024} MB dan katta.");
        }
        if (dto is null)
            return V2Results.Validation("Eksport bo'sh.");
        if (dto.SchemaVersion != SupportedSchemaVersion)
            return V2Results.Validation($"Eksport versiyasi {dto.SchemaVersion} — server {SupportedSchemaVersion} ni kutadi (dasturni yangilang).");
        var installation = caller.InstallationId;

        using var lease = await payrollGate.EnterAsync(installation);
        await writeGate.Lock.WaitAsync(); // voqealar Seq'i
        try
        {
            var notEmpty = await db.Periods.AnyAsync(p => EF.Property<Guid>(p, ServerDb.InstallationColumn) == installation)
                           || await db.Lines.AnyAsync(l => EF.Property<Guid>(l, ServerDb.InstallationColumn) == installation)
                           || await db.Advances.AnyAsync(a => EF.Property<Guid>(a, ServerDb.InstallationColumn) == installation);
            if (notEmpty)
                return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.InstallationNotEmpty,
                    "Serverda oylik ma'lumoti bor — ko'chirish faqat bo'sh o'rnatmaga.");

            await using var tx = await db.Database.BeginTransactionAsync();
            var (summary, staffIds) = await ApplyAsync(dto, db, caller, clock.GetUtcNow());
            await db.SaveChangesAsync();

            // v1 nusxa (telefon/agent) — xodim, jadval chegarasi (H14) yangi holatdan
            await ws.LoadAsync(installation);
            await ws.SyncSnapshotsAsync(staffIds);
            V2Audit.Add(db, caller, clock.GetUtcNow(), "Installation", installation, "ImportLegacy", null,
                $"{dto.SourcePath}: {string.Join(", ", summary.Tables.Where(t => t.Rows > 0).Select(t => $"{t.Name}={t.Rows}"))}");
            if (http.RequestServices.GetService<Probe>()?.BeforeFinalSave is { } probe)
                await probe();
            await db.SaveChangesAsync();
            await tx.CommitAsync();

            foreach (var topic in new[] { SyncTopic.Settings, SyncTopic.Schedules, SyncTopic.Employees, SyncTopic.Events, SyncTopic.Payroll })
                sync.Nudge(installation, topic);
            return Results.Ok(summary);
        }
        catch (BadData ex)
        {
            return V2Results.Validation(ex.Message);
        }
        finally
        {
            writeGate.Lock.Release();
        }
    }

    private static async Task<(ImportLegacyResponse Summary, List<Guid> StaffIds)> ApplyAsync(LegacyExportDto dto, ServerDb db, V2Caller caller, DateTimeOffset now)
    {
        var installation = caller.InstallationId;
        var warnings = new List<string>();
        IQueryable<T> Of<T>(DbSet<T> set) where T : class =>
            set.Where(x => EF.Property<Guid>(x, ServerDb.InstallationColumn) == installation);
        T Added<T>(T entity) where T : class
        {
            db.Add(entity);
            db.SetInstallation(entity, installation);
            return entity;
        }

        // ---- Sozlamalar ----
        var settings = Table<Domain.AppSettings>(dto, "Settings").FirstOrDefault() ?? throw new BadData("Settings bo'sh.");
        var row = await db.Settings.FirstOrDefaultAsync(s => s.InstallationId == installation);
        if (row is null)
            db.Settings.Add(row = new InstallationSettings { InstallationId = installation });
        row.CompanyName = settings.CompanyName.Trim().Length > 0 ? settings.CompanyName.Trim() : row.CompanyName;
        row.DaysInMonth = settings.DaysInMonth;
        row.HoursPerDay = settings.HoursPerDay;
        row.ShortInputEnabled = settings.ShortInputEnabled;
        row.LateGraceMinutes = settings.LateGraceMinutes;
        row.AbsentAfterMinutes = settings.AbsentAfterMinutes;
        row.GreenPercent = settings.GreenPercent;
        row.YellowPercent = settings.YellowPercent;
        row.OvertimePolicy = settings.OvertimePolicy;
        row.OvertimeValue = settings.OvertimeValue;
        row.UpdatedAt = now;

        // ---- Almashtiriladigan ro'yxatlar (seed ham): Id bo'yicha yangilash, eskida yo'qlari olib tashlanadi ----
        void Replace<T>(List<T> server, List<T> imported, Func<T, Guid> key, Func<T, string>? label) where T : class
        {
            var incoming = imported.ToDictionary(key);
            foreach (var s in server)
            {
                if (incoming.Remove(key(s), out var fresh))
                {
                    var before = label?.Invoke(s);
                    db.Entry(s).CurrentValues.SetValues(fresh);
                    if (label is not null && before != label(s))
                        warnings.Add($"Almashtirildi: {typeof(T).Name} «{before}» → «{label(s)}»");
                }
                else
                {
                    db.Remove(s);
                    if (label is not null)
                        warnings.Add($"Olib tashlandi: {typeof(T).Name} «{label(s)}» (eski bazada yo'q)");
                }
            }
            foreach (var fresh in incoming.Values)
                Added(fresh);
        }

        var branches = Table<Domain.Branch>(dto, "Branches");
        var schedules = Table<Domain.WorkSchedule>(dto, "Schedules");
        var employees = Table<Domain.Employee>(dto, "Employees");
        foreach (var e in employees)
            RequireLimits("Employees", e.Id, e.MonthlySalary, e.DailyRate);
        var branchIds = branches.Select(b => b.Id).ToHashSet();
        var scheduleIds = schedules.Select(s => s.Id).ToHashSet();

        // Biriktirish va istisnolar — to'liq eski bazadan (oldin olib tashlanadi: jadval/tarmoq o'chirilishidan oldin)
        db.RemoveRange(await Of(db.ScheduleAssignments).ToListAsync());
        db.RemoveRange(await Of(db.ScheduleOverrides).ToListAsync());
        db.RemoveRange(await Of(db.ExcusedDays).ToListAsync());

        // ---- Xodimlar: Id bo'yicha eski qiymatlar; serverdagi boshqalari qoladi (tarmog'i yo'qolsa — tarmoqsiz) ----
        var staff = await Of(db.Staff).ToListAsync();
        var incomingStaff = employees.ToDictionary(e => e.Id);
        foreach (var s in staff)
        {
            if (incomingStaff.Remove(s.Id, out var fresh))
                db.Entry(s).CurrentValues.SetValues(fresh);
            else if (s.BranchId is { } b && !branchIds.Contains(b))
            {
                s.BranchId = null;
                warnings.Add($"Faqat serverdagi xodim «{s.FullName}» — tarmog'i eski bazada yo'q, tarmoqsiz qoldi.");
            }
        }
        foreach (var fresh in incomingStaff.Values)
            Added(fresh);
        Replace(await Of(db.Branches).ToListAsync(), branches, b => b.Id, b => b.Name);
        Replace(await Of(db.Schedules).ToListAsync(), schedules, s => s.Id, s => s.Name);

        var staffIds = employees.Select(e => e.Id).Union(staff.Select(s => s.Id)).ToHashSet();
        void RequireEmployee(Guid id, string table)
        {
            if (!staffIds.Contains(id))
                throw new BadData($"{table}: xodim topilmadi ({id}).");
        }
        foreach (var a in Table<Domain.EmployeeScheduleAssignment>(dto, "ScheduleAssignments"))
        {
            RequireEmployee(a.EmployeeId, "ScheduleAssignments");
            if (a.ScheduleId is { } sid && !scheduleIds.Contains(sid))
                throw new BadData($"ScheduleAssignments: jadval topilmadi ({sid}).");
            Added(a);
        }
        foreach (var o in Table<Domain.ScheduleOverride>(dto, "ScheduleOverrides"))
        {
            RequireEmployee(o.EmployeeId, "ScheduleOverrides");
            Added(o);
        }
        foreach (var x in Table<Domain.ExcusedDay>(dto, "ExcusedDays"))
        {
            RequireEmployee(x.EmployeeId, "ExcusedDays");
            Added(x);
        }

        // ---- Oylar, qatorlar, avanslar (bo'sh — shunchaki qo'shiladi) ----
        var periods = Table<Domain.PayrollPeriod>(dto, "Periods");
        var lines = Table<Domain.PayrollLine>(dto, "Lines");
        var advances = Table<Domain.Advance>(dto, "Advances");
        foreach (var l in lines)
            RequireLimits("Lines", l.Id, l.MonthlySalary, l.DailyRate, l.BasePay, l.OvertimePay, days: l.DaysWorked);
        foreach (var a in advances)
            RequireLimits("Advances", a.Id, a.Amount);
        var periodIds = periods.Select(p => p.Id).ToHashSet();
        var lineIds = lines.Select(l => l.Id).ToHashSet();
        foreach (var p in periods)
        {
            p.Lines = [];
            Added(p);
        }
        foreach (var l in lines)
        {
            if (!periodIds.Contains(l.PeriodId))
                throw new BadData($"Lines: oy topilmadi ({l.PeriodId}).");
            RequireEmployee(l.EmployeeId, "Lines");
            if (l.BranchId is { } b && !branchIds.Contains(b))
                throw new BadData($"Lines: tarmoq topilmadi ({b}).");
            l.Advances = [];
            l.Employee = null;
            Added(l);
        }
        foreach (var a in advances)
        {
            if (!lineIds.Contains(a.PayrollLineId))
                throw new BadData($"Advances: qator topilmadi ({a.PayrollLineId}).");
            Added(a);
        }

        // ---- Voqealar: Id bo'yicha birlashtirish (desktop ularni serverdan olgan; yo'qlari — yangi Seq bilan) ----
        var events = Table<Domain.AttendanceEvent>(dto, "AttendanceEvents");
        var ids = events.Select(e => e.Id).ToList();
        var existing = new Dictionary<Guid, AttendanceEvent>();
        foreach (var chunk in ids.Chunk(1000))
            foreach (var e in await db.Events.Where(x => chunk.Contains(x.Id)).ToListAsync())
                existing[e.Id] = e;
        var devices = (await db.Devices.AsNoTracking().Where(d => d.InstallationId == installation).Select(d => d.Id).ToListAsync()).ToHashSet();
        int present = 0, foreign = 0, orphan = 0, unknownDevice = 0, voidedNow = 0;
        foreach (var e in events)
        {
            if (existing.TryGetValue(e.Id, out var server))
            {
                if (server.InstallationId != installation)
                {
                    foreign++;
                    continue;
                }
                present++;
                if (e.IsVoided && !server.IsVoided) // desktopda bekor qilingan, serverga yetmagan
                {
                    server.IsVoided = true;
                    server.VoidedAt = e.VoidedAt ?? now;
                    server.VoidReason = e.VoidReason;
                    server.Seq = await Endpoints.NextSeqAsync(db);
                    voidedNow++;
                }
                continue;
            }
            if (!staffIds.Contains(e.EmployeeId))
            {
                orphan++;
                continue;
            }
            var deviceId = e.DeviceId is { } d && devices.Contains(d) ? d : (Guid?)null;
            if (e.DeviceId is not null && deviceId is null)
                unknownDevice++;
            db.Events.Add(new AttendanceEvent
            {
                Seq = await Endpoints.NextSeqAsync(db),
                Id = e.Id,
                InstallationId = installation,
                EmployeeId = e.EmployeeId,
                Type = e.Type == Domain.AttendanceEventType.In ? AttendanceType.In : AttendanceType.Out,
                OccurredAt = e.OccurredAt,
                DeviceId = deviceId,
                ReceivedAt = e.ReceivedAt ?? now,
                IsVoided = e.IsVoided,
                VoidedAt = e.VoidedAt,
                VoidReason = e.VoidReason,
                Note = e.Note,
            });
        }
        if (present > 0)
            warnings.Add($"{present} voqea serverda bor edi (o'tkazildi){(voidedNow > 0 ? $", {voidedNow} tasi bekor qilindi (desktopda bekor qilingan)" : "")}.");
        if (foreign > 0)
            warnings.Add($"{foreign} voqea Id'si boshqa o'rnatmada — o'tkazildi.");
        if (orphan > 0)
            warnings.Add($"{orphan} voqea xodimi topilmadi — o'tkazildi.");
        if (unknownDevice > 0)
            warnings.Add($"{unknownDevice} voqea qurilmasi serverda yo'q — manbasiz (qo'lda) yozildi.");

        // ---- Desktop audit → AuditLog (yangi Id'lar) ----
        foreach (var a in Table<Domain.AuditEntry>(dto, "Audit").OrderBy(a => a.Id))
            db.AuditLog.Add(new AuditRecord
            {
                InstallationId = installation,
                At = a.At,
                UserLogin = ImportLogin,
                Entity = a.Entity,
                EntityId = a.EntityId,
                EmployeeId = a.Entity == "Employee" ? a.EntityId : null,
                PeriodId = a.Entity == "PayrollPeriod" ? a.EntityId : null,
                Field = a.Field,
                OldValue = a.OldValue,
                NewValue = a.NewValue,
                Comment = a.Comment,
            });

        // ---- Ko'chirilmaydiganlar ----
        if (Rows(dto, "RolePins") > 0)
            warnings.Add("Rol PIN'lari ko'chirilmaydi — serverda foydalanuvchi hisoblari ishlatiladi.");
        var missingDevices = Table<Domain.Device>(dto, "Devices").Count(d => !devices.Contains(d.Id));
        if (missingDevices > 0)
            warnings.Add($"Desktopdagi {missingDevices} qurilma serverda yo'q — ko'chirilmadi (server ro'yxati asosiy).");

        // ---- Xulosa: export bilan bir xil formula (PeriodSummary) — kuzatilayotgan qatorlarga tegmasdan, nusxalarda ----
        var byLine = advances.ToLookup(a => a.PayrollLineId);
        var byPeriod = lines.ToLookup(l => l.PeriodId);
        var sums = periods.OrderBy(p => p.Year).ThenBy(p => p.Month).Select(p =>
        {
            var s = Domain.PeriodSummary.Of(byPeriod[p.Id].Select(l => new Domain.PayrollLine
            {
                PayMode = l.PayMode, DaysWorked = l.DaysWorked, DailyRate = l.DailyRate, BasePay = l.BasePay, OvertimePay = l.OvertimePay,
                Advances = byLine[l.Id].ToList(),
            }));
            return new PeriodSumsDto(p.Year, p.Month, s.Total, s.AdvanceTotal, s.Remainder, s.DaysWorked);
        }).ToList();
        var counts = dto.Tables.Keys.Select(name => new TableCountDto(name, Rows(dto, name))).ToList();
        return (new ImportLegacyResponse(counts, sums, warnings), staffIds.ToList());
    }

    /// <summary>B4 (2e): API bilan bir xil chegaralar (pul 0..MaxMoney, kun 0..MaxDaysWorked) — hech narsa yozilmasdan rad etiladi.</summary>
    private static void RequireLimits(string table, Guid id, long a, long b = 0, long c = 0, long d = 0, decimal days = 0)
    {
        if (!V2Limits.IsMoney(a) || !V2Limits.IsMoney(b) || !V2Limits.IsMoney(c) || !V2Limits.IsMoney(d) || days is < 0 or > ApiV2.MaxDaysWorked)
            throw new BadData($"{table}: qiymat chegaradan tashqari ({id}).");
    }
}
