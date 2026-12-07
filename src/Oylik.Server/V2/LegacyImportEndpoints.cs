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
/// eski qiymatlar bilan yangilanadi (serverdagi boshqalari qoladi; eski bazada o'chirilgani — nofaol) + v1 nusxa; voqealar Id bo'yicha
/// birlashtiriladi (manbasi — terminal qurilmasi — saqlanadi); desktop audit AuditLog'ga («desktop-import»). Hisoblar, PIN'lar, yuzlar,
/// telefonlarga tegilmaydi. Hammasi bitta tranzaksiyada.
/// <para>
/// B4 (4a): fayl boshqa o'rnatmadan bo'lsa — 409 INSTALLATION_MISMATCH (<c>?allowInstallationMismatch=true</c> — ongli ravishda).
/// Saqlangach (commit'dan oldin, shu tranzaksiyada) bazadan QAYTA O'QILADI: jadval sonlari — fayldagi Id'lar bo'yicha shu o'rnatmada,
/// oy yig'indilari — saqlangan qatorlardan. Fayldan farq qilsa yoki voqea boshqa o'rnatmada, yetim, manbasi yo'qolgan bo'lsa —
/// rollback va 409 IMPORT_MISMATCH (Detail — ro'yxat). Javobdagi <c>Tables</c>/<c>Sums</c> — bazadan, <c>Expected</c> — fayldan.
/// </para>
/// </summary>
public static class LegacyImportEndpoints
{
    public const string ImportLogin = "desktop-import";
    public const int SupportedSchemaVersion = 1;
    public const long MaxBodyBytes = 512L * 1024 * 1024;

    /// <summary>B4 (4a): voqea manbasi (terminal) serverda hech qayerda yo'q — shu Id bilan yaratiladigan qurilma nomi.</summary>
    public const string MigratedTerminalName = "Terminal (ko'chirilgan)";

    /// <summary>Ko'chirilmaydigan jadvallar — tekshiruvga (Tables/Expected) kirmaydi: rol PIN'lari (server hisoblari), telefonlar (server ro'yxati asosiy).</summary>
    public static readonly IReadOnlySet<string> NotMigrated = new HashSet<string>(StringComparer.Ordinal) { "RolePins", "Devices" };

    /// <summary>409 IMPORT_MISMATCH Detail'ida har sabab uchun ko'rsatiladigan Id'lar soni.</summary>
    public const int MaxListedIds = 5;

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

        /// <summary>Saqlangandan keyin, bazadan qayta o'qishdan OLDIN — tekshiruv haqiqatan bazani o'qishini sinash uchun.</summary>
        public Func<ServerDb, Task>? BeforeVerify { get; set; }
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

        // B4 (4a): fayl boshqa o'rnatmaniki (eski desktop shu Id bilan ro'yxatdan o'tgan) — adashib boshqa o'rnatmaga ko'chirilmasin
        Guid fileInstallation;
        try
        {
            fileInstallation = Table<Domain.AppSettings>(dto, "Settings").FirstOrDefault()?.InstallationId ?? Guid.Empty;
        }
        catch (BadData ex)
        {
            return V2Results.Validation(ex.Message);
        }
        var foreignFile = fileInstallation != Guid.Empty && fileInstallation != installation;
        if (foreignFile && !(bool.TryParse(http.Request.Query[ApiV2.AllowInstallationMismatchQuery].ToString(), out var allow) && allow))
            return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.InstallationMismatch,
                "Eksport fayli boshqa o'rnatmadan — shu o'rnatmaga ko'chirish uchun ongli tasdiq kerak.",
                $"Fayl: {fileInstallation}; server: {installation}.");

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
            var auditBefore = await db.AuditLog.Where(a => a.InstallationId == installation).MaxAsync(a => (long?)a.Id) ?? 0;
            var plan = await ApplyAsync(dto, db, installation, clock.GetUtcNow(), ws.Zone);
            if (foreignFile)
                plan.Warnings.Insert(0, $"Fayl boshqa o'rnatmadan ({fileInstallation}) — ongli tasdiq bilan shu o'rnatmaga ko'chirildi.");
            await db.SaveChangesAsync();

            // v1 nusxa (telefon/agent) — xodim, jadval chegarasi (H14) yangi holatdan
            await ws.LoadAsync(installation);
            await ws.SyncSnapshotsAsync(plan.StaffIds);
            V2Audit.Add(db, caller, clock.GetUtcNow(), "Installation", installation, "ImportLegacy", null,
                $"{dto.SourcePath}: {string.Join(", ", plan.Expected.Where(t => t.Rows > 0).Select(t => $"{t.Name}={t.Rows}"))}"
                + (foreignFile ? $"; fayl o'rnatmasi {fileInstallation}" : ""));
            var probe = http.RequestServices.GetService<Probe>();
            if (probe?.BeforeFinalSave is { } beforeFinalSave)
                await beforeFinalSave();
            await db.SaveChangesAsync();

            // B4 (4a): bazadan qayta o'qish — javob shundan; fayldan farq bo'lsa hech narsa qolmaydi
            if (probe?.BeforeVerify is { } beforeVerify)
                await beforeVerify(db);
            var (response, problems) = await VerifyAsync(db, installation, auditBefore, plan);
            if (problems.Count > 0)
            {
                await tx.RollbackAsync();
                return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.ImportMismatch,
                    "Ko'chirish tekshiruvi: bazadagi ma'lumot fayldan farq qiladi — import bekor qilindi.", string.Join("; ", problems), response);
            }
            await tx.CommitAsync();

            foreach (var topic in new[] { SyncTopic.Settings, SyncTopic.Schedules, SyncTopic.Employees, SyncTopic.Events, SyncTopic.Payroll })
                sync.Nudge(installation, topic);
            if (plan.Placeholders > 0)
                sync.Nudge(installation, SyncTopic.Devices);
            return Results.Ok(response);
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

    /// <summary>Yozilgan narsa va tekshiruv uchun fayldagi qiymatlar.</summary>
    private sealed class Plan
    {
        public List<string> Warnings { get; } = [];
        public List<Guid> StaffIds { get; set; } = [];

        /// <summary>Jadval → fayldagi Id'lar (bazadan sanash uchun).</summary>
        public Dictionary<string, List<Guid>> Ids { get; } = new(StringComparer.Ordinal);

        public List<Domain.EmployeeTombstone> Tombstones { get; set; } = [];
        public List<Domain.AttendanceEvent> Events { get; set; } = [];

        /// <summary>Faqat boshqa o'rnatmada bor qurilmalar — voqea manbasi ko'chmaydi (tekshiruv rad etadi).</summary>
        public HashSet<Guid> ForeignDevices { get; } = [];

        public int Placeholders { get; set; }
        public List<TableCountDto> Expected { get; set; } = [];
        public List<PeriodSumsDto> Sums { get; set; } = [];
    }

    private static Guid? SourceOf(Domain.AttendanceEvent e) => e.DeviceId is { } d && d != Guid.Empty ? d : null;

    private static AttendanceType TypeOf(Domain.AttendanceEvent e) =>
        e.Type == Domain.AttendanceEventType.In ? AttendanceType.In : AttendanceType.Out;

    private static async Task<Plan> ApplyAsync(LegacyExportDto dto, ServerDb db, Guid installation, DateTimeOffset now, TimeZoneInfo zone)
    {
        var plan = new Plan();
        var warnings = plan.Warnings;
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

        // B4 (4a): eski bazada o'chirilgan xodim (tombstone) serverda (eski v1 sinxronidan) faol qolgan bo'lsa — nofaol (tirilmaydi);
        // serverda yo'q bo'lsa — hech narsa yaratilmaydi
        plan.Tombstones = Table<Domain.EmployeeTombstone>(dto, "EmployeeTombstones");
        var importedIds = employees.Select(e => e.Id).ToHashSet();
        var deactivated = 0;
        foreach (var t in plan.Tombstones)
        {
            if (importedIds.Contains(t.Id) || staff.FirstOrDefault(s => s.Id == t.Id) is not { IsActive: true } gone)
                continue;
            gone.IsActive = false;
            gone.UpdatedAt = now;
            deactivated++;
        }
        if (deactivated > 0)
            warnings.Add($"{deactivated} xodim eski bazada o'chirilgan — serverda nofaol qilindi.");

        var staffIds = employees.Select(e => e.Id).Union(staff.Select(s => s.Id)).ToHashSet();
        void RequireEmployee(Guid id, string table)
        {
            if (!staffIds.Contains(id))
                throw new BadData($"{table}: xodim topilmadi ({id}).");
        }
        var assignments = Table<Domain.EmployeeScheduleAssignment>(dto, "ScheduleAssignments");
        foreach (var a in assignments)
        {
            RequireEmployee(a.EmployeeId, "ScheduleAssignments");
            if (a.ScheduleId is { } sid && !scheduleIds.Contains(sid))
                throw new BadData($"ScheduleAssignments: jadval topilmadi ({sid}).");
            Added(a);
        }
        var overrides = Table<Domain.ScheduleOverride>(dto, "ScheduleOverrides");
        foreach (var o in overrides)
        {
            RequireEmployee(o.EmployeeId, "ScheduleOverrides");
            Added(o);
        }
        var excused = Table<Domain.ExcusedDay>(dto, "ExcusedDays");
        foreach (var x in excused)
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
        // Fayl qiymatlaridan xulosa — qatorlar kuzatuvga olinishidan (Advances tozalanishidan) oldin
        plan.Sums = SumsOf(periods, lines, advances);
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
        plan.Events = events;
        var existing = new Dictionary<Guid, AttendanceEvent>();
        foreach (var chunk in events.Select(e => e.Id).Chunk(1000))
            foreach (var e in await db.Events.Where(x => chunk.Contains(x.Id)).ToListAsync())
                existing[e.Id] = e;

        // B4 (4a): manba (DeviceId) saqlanadi. Shu o'rnatmada bor — o'sha; faqat boshqa o'rnatmada bor — ko'chmaydi (tekshiruv rad
        // etadi: avval o'rnatmalarni birlashtirish kerak); hech qayerda yo'q (eski desktop o'zi o'qigan terminal) — shu Id bilan qurilma
        var devices = (await db.Devices.AsNoTracking().Where(d => d.InstallationId == installation).Select(d => d.Id).ToListAsync()).ToHashSet();
        var missing = events.Select(SourceOf).OfType<Guid>().Distinct().Where(id => !devices.Contains(id)).ToList();
        foreach (var chunk in missing.Chunk(1000))
            plan.ForeignDevices.UnionWith(await db.Devices.AsNoTracking()
                .Where(d => d.InstallationId != installation && chunk.Contains(d.Id)).Select(d => d.Id).ToListAsync());
        var terminalNames = (await db.Terminals.AsNoTracking()
                .Where(t => t.InstallationId == installation && t.DeviceId != null).Select(t => new { t.DeviceId, t.Name }).ToListAsync())
            .GroupBy(t => t.DeviceId!.Value).ToDictionary(g => g.Key, g => g.First().Name);
        foreach (var id in missing.Where(id => !plan.ForeignDevices.Contains(id)))
        {
            db.Devices.Add(new Device
            {
                Id = id,
                InstallationId = installation,
                Name = terminalNames.GetValueOrDefault(id) is { Length: > 0 } name ? name : MigratedTerminalName,
                TokenHash = TerminalDevices.TokenHashOf(installation, id),
                PairedAt = now,
            });
            devices.Add(id);
            plan.Placeholders++;
        }
        if (plan.Placeholders > 0)
            warnings.Add($"{plan.Placeholders} voqea manbasi (terminal) serverda yo'q edi — shu Id bilan «{MigratedTerminalName}» qurilmasi yaratildi.");

        int present = 0, voidedNow = 0, restored = 0;
        foreach (var e in events)
        {
            var deviceId = SourceOf(e) is { } d && devices.Contains(d) ? d : (Guid?)null; // boshqa o'rnatmaniki — tekshiruv rad etadi
            if (existing.TryGetValue(e.Id, out var server))
            {
                if (server.InstallationId != installation)
                    continue; // boshqa o'rnatmada — tekshiruv rad etadi
                present++;
                var changed = false;
                if (e.IsVoided && !server.IsVoided) // desktopda bekor qilingan, serverga yetmagan
                {
                    server.IsVoided = true;
                    server.VoidedAt = e.VoidedAt ?? now;
                    server.VoidReason = e.VoidReason;
                    voidedNow++;
                    changed = true;
                }
                if (server.DeviceId is null && deviceId is not null) // avvalgi ko'chirish manbani o'chirgan — tiklanadi
                {
                    server.DeviceId = deviceId;
                    restored++;
                    changed = true;
                }
                if (changed)
                    server.Seq = await Endpoints.NextSeqAsync(db);
                continue;
            }
            if (!staffIds.Contains(e.EmployeeId))
                continue; // yetim — tekshiruv rad etadi
            db.Events.Add(new AttendanceEvent
            {
                Seq = await Endpoints.NextSeqAsync(db),
                Id = e.Id,
                InstallationId = installation,
                EmployeeId = e.EmployeeId,
                Type = TypeOf(e),
                OccurredAt = TimeZoneInfo.ConvertTime(e.OccurredAt, zone), // eski bazada +00:00 — o'rnatma vaqti (o'sha lahza)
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
        if (restored > 0)
            warnings.Add($"{restored} voqeaning manbasi (qurilma) serverda yo'qolgan edi — tiklandi.");

        // ---- Desktop audit → AuditLog (yangi Id'lar). B4 (4a): uzun maydon kesiladi (yiqitmaydi); xodim/oy filtri to'ldiriladi ----
        var lineOwner = lines.ToDictionary(l => l.Id, l => (l.EmployeeId, l.PeriodId));
        var advanceLine = advances.ToDictionary(a => a.Id, a => a.PayrollLineId);
        var eventOwner = new Dictionary<Guid, Guid>();
        foreach (var e in events)
            eventOwner.TryAdd(e.Id, e.EmployeeId);
        (Guid? Employee, Guid? Period) Owner(Domain.AuditEntry a)
        {
            switch (a.Entity)
            {
                case "Employee" or "ScheduleOverride" or "ExcusedDay": // Core: istisnolarda EntityId = xodim
                    return (a.EntityId, null);
                case "PayrollPeriod":
                    return (null, a.EntityId);
                case Domain.AttendanceEngine.EntityName:
                    return (eventOwner.TryGetValue(a.EntityId, out var employee) ? (Guid?)employee : null, null);
                case "PayrollLine" when lineOwner.TryGetValue(a.EntityId, out var line):
                    return (line.EmployeeId, line.PeriodId);
                case "Advance" when advanceLine.TryGetValue(a.EntityId, out var lineId) && lineOwner.TryGetValue(lineId, out var owner):
                    return (owner.EmployeeId, owner.PeriodId);
                default:
                    return (null, null);
            }
        }
        foreach (var a in Table<Domain.AuditEntry>(dto, "Audit").OrderBy(a => a.Id))
        {
            var (employeeId, periodId) = Owner(a);
            db.AuditLog.Add(new AuditRecord
            {
                InstallationId = installation,
                At = a.At,
                UserLogin = ImportLogin,
                Entity = V2Audit.Clip(a.Entity ?? "", AuditRecord.EntityMaxLength)!,
                EntityId = a.EntityId,
                EmployeeId = employeeId,
                PeriodId = periodId,
                Field = V2Audit.Clip(a.Field ?? "", AuditRecord.FieldMaxLength)!,
                OldValue = V2Audit.Clip(a.OldValue),
                NewValue = V2Audit.Clip(a.NewValue),
                Comment = V2Audit.Clip(a.Comment),
            });
        }

        // ---- Ko'chirilmaydiganlar ----
        if (Rows(dto, "RolePins") > 0)
            warnings.Add("Rol PIN'lari ko'chirilmaydi — serverda foydalanuvchi hisoblari ishlatiladi.");
        var missingPhones = Table<Domain.Device>(dto, "Devices").Count(d => !devices.Contains(d.Id));
        if (missingPhones > 0)
            warnings.Add($"Desktopdagi {missingPhones} qurilma serverda yo'q — ko'chirilmadi (server ro'yxati asosiy).");

        plan.StaffIds = staffIds.ToList();
        plan.Ids["Branches"] = [.. branchIds];
        plan.Ids["Schedules"] = [.. scheduleIds];
        plan.Ids["Employees"] = [.. importedIds];
        plan.Ids["ScheduleAssignments"] = assignments.Select(a => a.Id).ToList();
        plan.Ids["ScheduleOverrides"] = overrides.Select(o => o.Id).ToList();
        plan.Ids["ExcusedDays"] = excused.Select(x => x.Id).ToList();
        plan.Ids["Periods"] = [.. periodIds];
        plan.Ids["Lines"] = [.. lineIds];
        plan.Ids["Advances"] = advances.Select(a => a.Id).ToList();
        plan.Expected = dto.Tables.Keys.Where(name => !NotMigrated.Contains(name)).Select(name => new TableCountDto(name, Rows(dto, name))).ToList();
        return plan;
    }

    /// <summary>
    /// B4 (4a): saqlangan holatni bazadan qayta o'qiydi (kuzatuvsiz so'rovlar — shu tranzaksiyada): jadval sonlari fayldagi Id'lar bo'yicha
    /// shu o'rnatmada, voqealar maydonlari bilan, oy yig'indilari saqlangan qatorlardan. <c>Problems</c> bo'sh emas — import bekor qilinadi.
    /// </summary>
    private static async Task<(ImportLegacyResponse Response, List<string> Problems)> VerifyAsync(ServerDb db, Guid installation, long auditBefore, Plan plan)
    {
        IQueryable<T> Of<T>(DbSet<T> set) where T : class =>
            set.AsNoTracking().Where(x => EF.Property<Guid>(x, ServerDb.InstallationColumn) == installation);
        async Task<int> CountAsync<T>(DbSet<T> set, IEnumerable<Guid> ids, bool activeOnly = false) where T : class
        {
            var n = 0;
            foreach (var chunk in ids.Distinct().Chunk(1000))
            {
                var rows = Of(set).Where(x => chunk.Contains(EF.Property<Guid>(x, "Id")));
                n += await (activeOnly ? rows.Where(x => EF.Property<bool>(x, "IsActive")) : rows).CountAsync();
            }
            return n;
        }

        // ---- Voqealar: har biri shu o'rnatmada, o'sha xodim/tur/vaqt, manbasi va bekor qilinishi bilan ----
        var stored = new Dictionary<Guid, AttendanceEvent>();
        foreach (var chunk in plan.Events.Select(e => e.Id).Chunk(1000))
            foreach (var e in await db.Events.AsNoTracking().Where(x => chunk.Contains(x.Id)).ToListAsync())
                stored[e.Id] = e;
        var staff = plan.StaffIds.ToHashSet();
        var reasons = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var verifiedEvents = 0;
        foreach (var e in plan.Events)
        {
            string? reason;
            if (!stored.TryGetValue(e.Id, out var s))
                reason = staff.Contains(e.EmployeeId) ? "voqea yozilmadi" : "voqea xodimi topilmadi (yetim)";
            else if (s.InstallationId != installation)
                reason = "voqea Id'si boshqa o'rnatmada";
            else if (s.EmployeeId != e.EmployeeId || s.Type != TypeOf(e) || Math.Abs(s.OccurredAtUtc.UtcTicks - e.OccurredAt.UtcTicks) >= 10) // PG: µs
                reason = "voqea serverdagidan farq qiladi";
            else if (SourceOf(e) is { } device && s.DeviceId != device)
                reason = plan.ForeignDevices.Contains(device) ? "voqea manbasi (qurilma) boshqa o'rnatmada"
                    : s.DeviceId is null ? "voqea manbasi yo'qolgan" : "voqea manbasi boshqa qurilma";
            else if (e.IsVoided && !s.IsVoided)
                reason = "bekor qilingan voqea faol";
            else
                reason = null;
            if (reason is null)
                verifiedEvents++;
            else if (reasons.TryGetValue(reason, out var ids))
                ids.Add(e.Id);
            else
                reasons[reason] = [e.Id];
        }

        // ---- Jadval sonlari (Expected — fayldan) ----
        var problems = new List<string>();
        var tables = new List<TableCountDto>();
        foreach (var expected in plan.Expected)
        {
            var ids = plan.Ids.GetValueOrDefault(expected.Name) ?? [];
            var rows = expected.Name switch
            {
                "Settings" => await db.Settings.AsNoTracking().CountAsync(s => s.InstallationId == installation),
                "Branches" => await CountAsync(db.Branches, ids),
                "Schedules" => await CountAsync(db.Schedules, ids),
                "Employees" => await CountAsync(db.Staff, ids),
                // o'chirilgani shu o'rnatmada faol emas (yo'q yoki nofaol)
                "EmployeeTombstones" => plan.Tombstones.Count - await CountAsync(db.Staff, plan.Tombstones.Select(t => t.Id), activeOnly: true),
                "ScheduleAssignments" => await CountAsync(db.ScheduleAssignments, ids),
                "ScheduleOverrides" => await CountAsync(db.ScheduleOverrides, ids),
                "ExcusedDays" => await CountAsync(db.ExcusedDays, ids),
                "Periods" => await CountAsync(db.Periods, ids),
                "Lines" => await CountAsync(db.Lines, ids),
                "Advances" => await CountAsync(db.Advances, ids),
                "AttendanceEvents" => verifiedEvents,
                "Audit" => await db.AuditLog.AsNoTracking().CountAsync(a => a.InstallationId == installation && a.Id > auditBefore && a.UserLogin == ImportLogin),
                _ => 0, // server bilmaydigan jadval — ko'chmagan
            };
            tables.Add(new TableCountDto(expected.Name, rows));
            if (rows != expected.Rows)
                problems.Add($"{expected.Name}: faylda {expected.Rows}, bazada {rows}");
        }
        foreach (var (reason, ids) in reasons)
            problems.Add($"{reason}: {ids.Count} ({string.Join(", ", ids.Take(MaxListedIds))}{(ids.Count > MaxListedIds ? ", …" : "")})");

        // ---- Oy yig'indilari — saqlangan qatorlar va avanslardan (fayldagi oylar bo'yicha, shu oylarning hamma qatorlari) ----
        var periodIds = plan.Ids["Periods"];
        var periods = new List<Domain.PayrollPeriod>();
        var lines = new List<Domain.PayrollLine>();
        foreach (var chunk in periodIds.Chunk(1000))
        {
            periods.AddRange(await Of(db.Periods).Where(p => chunk.Contains(p.Id)).ToListAsync());
            lines.AddRange(await Of(db.Lines).Where(l => chunk.Contains(l.PeriodId)).ToListAsync());
        }
        var advances = new List<Domain.Advance>();
        foreach (var chunk in lines.Select(l => l.Id).Chunk(1000))
            advances.AddRange(await Of(db.Advances).Where(a => chunk.Contains(a.PayrollLineId)).ToListAsync());
        var sums = SumsOf(periods, lines, advances);
        var storedSums = sums.ToDictionary(s => (s.Year, s.Month));
        foreach (var expected in plan.Sums)
        {
            var actual = storedSums.GetValueOrDefault((expected.Year, expected.Month));
            if (actual != expected)
                problems.Add($"{expected.Year}-{expected.Month:00}: faylda Jami {expected.Total}, Avans {expected.Advance}, Qoldiq {expected.Remainder}, Kun {expected.Days}; "
                             + (actual is null ? "bazada yo'q" : $"bazada {actual.Total}, {actual.Advance}, {actual.Remainder}, {actual.Days}"));
        }
        return (new ImportLegacyResponse(tables, sums, plan.Warnings, plan.Expected), problems);
    }

    /// <summary>Export bilan bir xil formula (Core PeriodSummary) — kuzatilayotgan qatorlarga tegmasdan, nusxalarda.</summary>
    private static List<PeriodSumsDto> SumsOf(IEnumerable<Domain.PayrollPeriod> periods, IEnumerable<Domain.PayrollLine> lines, IEnumerable<Domain.Advance> advances)
    {
        var byLine = advances.ToLookup(a => a.PayrollLineId);
        var byPeriod = lines.ToLookup(l => l.PeriodId);
        return periods.OrderBy(p => p.Year).ThenBy(p => p.Month).Select(p =>
        {
            var s = Domain.PeriodSummary.Of(byPeriod[p.Id].Select(l => new Domain.PayrollLine
            {
                PayMode = l.PayMode, DaysWorked = l.DaysWorked, DailyRate = l.DailyRate, BasePay = l.BasePay, OvertimePay = l.OvertimePay,
                Advances = byLine[l.Id].ToList(),
            }));
            return new PeriodSumsDto(p.Year, p.Month, s.Total, s.AdvanceTotal, s.Remainder, s.DaysWorked);
        }).ToList();
    }

    /// <summary>B4 (2e): API bilan bir xil chegaralar (pul 0..MaxMoney, kun 0..MaxDaysWorked) — hech narsa yozilmasdan rad etiladi.</summary>
    private static void RequireLimits(string table, Guid id, long a, long b = 0, long c = 0, long d = 0, decimal days = 0)
    {
        if (!V2Limits.IsMoney(a) || !V2Limits.IsMoney(b) || !V2Limits.IsMoney(c) || !V2Limits.IsMoney(d) || days is < 0 or > ApiV2.MaxDaysWorked)
            throw new BadData($"{table}: qiymat chegaradan tashqari ({id}).");
    }
}
