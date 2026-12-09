using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// docs/api-v2.md §6, docs/reja-agent-kopterminal.md §1–2: terminallar nusxasi (yozuvchi faqat egasi — agent), holat
/// (DeviceId agentdan), desktop uchun o'qish, xom tanishlar → server qarori (rejim) → voqea (A10 manbalar orasida, idempotent).
/// </summary>
public static class TerminalV2Endpoints
{
    public const int MaxSerialLength = 64;

    public static void Map(WebApplication app)
    {
        app.MapPut(ApiV2.Routes.Terminals, PutTerminals).RequireCaller(CallerKind.Agent).WithBodyLimit(BodyLimits.Terminals);
        app.MapPost(ApiV2.Routes.TerminalStatus, PostStatus).RequireCaller(CallerKind.Agent).WithBodyLimit(BodyLimits.Terminals);
        app.MapGet(ApiV2.Routes.Terminals, GetTerminals).RequireUser(PayrollEndpoints.Readers);
        app.MapPost(ApiV2.Routes.TerminalTaps, PostTaps).RequireCaller(CallerKind.Agent).WithBodyLimit(BodyLimits.Batch);
    }

    private static IResult Owned(string serial) => V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.TerminalOwned,
        "Terminal boshqa agentga biriktirilgan.", $"Seriya: {serial}");

    /// <summary>Egasi bormi va u boshqa (hali mavjud) agentmi. Egasining kaliti o'chirilgan yoki bekor qilingan (4b-A) bo'lsa — yangi agent oladi.</summary>
    private static async Task<HashSet<Guid>> LiveAgentsAsync(ServerDb db, Guid installationId) =>
        (await db.ApiKeys.AsNoTracking().Where(k => k.InstallationId == installationId && k.Kind == ClientKind.Agent && k.RevokedAt == null)
            .Select(k => k.Id).ToListAsync()).ToHashSet();

    private static bool OwnedByOther(Terminal t, Guid agentId, HashSet<Guid> liveAgents) =>
        t.OwnerAgentId is { } owner && owner != agentId && liveAgents.Contains(owner);

    // ---------- PUT terminals (agent: to'liq ro'yxat) ----------

    private static async Task<IResult> PutTerminals(List<TerminalConfigDto> items, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var caller = Caller.Get(http);
        var agentId = caller.ApiKeyId!.Value;
        if (items.Count > ApiV2.MaxTerminals)
            return V2Results.Validation($"Ko'pi bilan {ApiV2.MaxTerminals} ta terminal.");
        var list = new List<(string Serial, string Name, TerminalConfigDto Dto)>();
        for (var i = 0; i < items.Count; i++)
        {
            var dto = items[i];
            var serial = dto.Serial?.Trim() ?? "";
            var name = string.IsNullOrWhiteSpace(dto.Name) ? $"Terminal {i + 1}" : dto.Name.Trim();
            if (serial.Length is 0 or > MaxSerialLength)
                return V2Results.Validation("Terminal seriyasi noto'g'ri.");
            if (name.Length > ApiV2.MaxTerminalNameLength)
                return V2Results.Validation($"Terminal nomi {ApiV2.MaxTerminalNameLength} belgidan oshmasin: {name}");
            if (!Enum.IsDefined(dto.Mode))
                return V2Results.Validation($"Terminal rejimi noto'g'ri: {serial}");
            if (list.Any(x => x.Serial == serial))
                return V2Results.Validation($"Seriya takrorlangan: {serial}");
            if (list.Any(x => string.Equals(x.Name, name, StringComparison.CurrentCultureIgnoreCase)))
                return V2Results.Validation($"Terminal nomi takrorlangan: {name}");
            list.Add((serial, name, dto));
        }

        var rows = await db.Terminals.Where(t => t.InstallationId == caller.InstallationId).ToListAsync();
        var live = await LiveAgentsAsync(db, caller.InstallationId);
        foreach (var (serial, _, _) in list)
            if (rows.FirstOrDefault(t => t.Serial == serial) is { } other && OwnedByOther(other, agentId, live))
                return Owned(serial);

        var now = clock.GetUtcNow();
        var devicesChanged = false;
        foreach (var (serial, name, dto) in list)
        {
            if (rows.FirstOrDefault(t => t.Serial == serial) is not { } row)
            {
                row = new Terminal { InstallationId = caller.InstallationId, Serial = serial };
                db.Terminals.Add(row);
                rows.Add(row);
            }
            row.OwnerAgentId = agentId;
            row.Name = name;
            row.Mode = dto.Mode;
            row.Enabled = dto.Enabled;
            row.Model = Clip(dto.Model, 100);
            row.Firmware = Clip(dto.Firmware, 100);
            row.LastIp = Clip(dto.LastIp, 100);
            row.UpdatedAt = now;
            if (row.DeviceId is { } deviceId)
                devicesChanged |= await TerminalDevices.RenameAsync(db, caller.InstallationId, deviceId, name);
        }
        // Agent ro'yxatidan olib tashlangan terminal — nusxadan ham (voqealar va qurilma nomi qoladi)
        foreach (var gone in rows.Where(t => t.OwnerAgentId == agentId && list.All(x => x.Serial != t.Serial)).ToList())
            db.Terminals.Remove(gone);
        await db.SaveChangesAsync();
        sync.Nudge(caller.InstallationId, SyncTopic.Terminals);
        if (devicesChanged)
            sync.Nudge(caller.InstallationId, SyncTopic.Devices);
        return Results.Ok(await ViewsAsync(db, caller.InstallationId));
    }

    private static string? Clip(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length <= max ? s.Trim() : s.Trim()[..max];

    // ---------- POST terminals/status (agent) ----------

    private static async Task<IResult> PostStatus(List<TerminalStatusV2Dto> items, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var caller = Caller.Get(http);
        var agentId = caller.ApiKeyId!.Value;
        if (items.Count > ApiV2.MaxTerminals)
            return V2Results.Validation($"Ko'pi bilan {ApiV2.MaxTerminals} ta terminal.");
        if (items.Any(s => s.DeviceId == Guid.Empty || string.IsNullOrWhiteSpace(s.Serial)))
            return V2Results.Validation("Seriya va DeviceId majburiy.");
        var rows = await db.Terminals.Where(t => t.InstallationId == caller.InstallationId).ToListAsync();
        var live = await LiveAgentsAsync(db, caller.InstallationId);
        foreach (var s in items)
        {
            if (rows.FirstOrDefault(t => t.Serial == s.Serial.Trim()) is not { } row)
                return V2Results.Validation($"Terminal ro'yxatda yo'q (avval PUT terminals): {s.Serial}");
            if (OwnedByOther(row, agentId, live))
                return Owned(row.Serial);
        }
        var now = clock.GetUtcNow();
        var (allowed, devicesChanged) = await TerminalDevices.EnsureAsync(db, caller.InstallationId,
            items.Select(s => s.DeviceId), now);
        foreach (var s in items)
            if (!allowed.Contains(s.DeviceId))
                return V2Results.Validation($"DeviceId boshqa qurilmaga tegishli: {s.Serial}");
        foreach (var s in items)
        {
            var row = rows.First(t => t.Serial == s.Serial.Trim());
            row.OwnerAgentId = agentId;
            row.Online = s.Online;
            row.LastSeenAt = s.LastSeenAt;
            row.LastError = Clip(s.LastError, 500);
            row.UsersCount = s.UsersCount;
            row.FacesCount = s.FacesCount;
            row.ClockDriftSec = s.ClockDriftSec;
            row.StatusAt = now;
            if (row.DeviceId != s.DeviceId)
            {
                row.DeviceId = s.DeviceId;
                devicesChanged |= await TerminalDevices.RenameAsync(db, caller.InstallationId, s.DeviceId, row.Name);
            }
        }
        await db.SaveChangesAsync();
        sync.Nudge(caller.InstallationId, SyncTopic.Terminals);
        if (devicesChanged)
            sync.Nudge(caller.InstallationId, SyncTopic.Devices);
        return Results.NoContent();
    }

    // ---------- GET terminals (desktop) ----------

    private static async Task<IResult> GetTerminals(HttpContext http, ServerDb db) =>
        Results.Ok(await ViewsAsync(db, V2Caller.Get(http).InstallationId));

    private static async Task<List<TerminalViewDto>> ViewsAsync(ServerDb db, Guid installationId)
    {
        var rows = await db.Terminals.AsNoTracking().Where(t => t.InstallationId == installationId).ToListAsync();
        var agents = await db.ApiKeys.AsNoTracking().Where(k => k.InstallationId == installationId && k.Kind == ClientKind.Agent)
            .ToDictionaryAsync(k => k.Id, k => k.Name);
        return rows.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).Select(t => new TerminalViewDto(
            new TerminalConfigDto(t.Serial, t.Name, t.Mode, t.Enabled, t.Model, t.Firmware, t.LastIp),
            t.StatusAt is null || t.DeviceId is null
                ? null
                : new TerminalStatusV2Dto(t.Serial, t.Online ?? false, t.LastSeenAt, t.LastError, t.UsersCount ?? 0, t.FacesCount ?? 0, t.ClockDriftSec, t.DeviceId.Value),
            t.OwnerAgentId, t.OwnerAgentId is { } o ? agents.GetValueOrDefault(o) : null, t.UpdatedAt)).ToList();
    }

    // ---------- POST terminal/taps (agent): xom tanish → qaror serverda ----------

    /// <summary>Voqea Id — deterministik: <c>hik-tap:{o'rnatma}:{seriya}:{SerialNo}:{vaqt UTC}</c> (MD5 → GUID).</summary>
    public static Guid TapEventId(Guid installationId, string serial, long serialNo, DateTimeOffset occurredAt) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes(
            $"hik-tap:{installationId:D}:{serial}:{serialNo.ToString(CultureInfo.InvariantCulture)}:{occurredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}")));

    /// <summary>Tugma rejimi: Hikvision attendanceStatus.</summary>
    private static AttendanceType? FromButton(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "checkin" or "breakin" or "overtimein" => AttendanceType.In,
        "checkout" or "breakout" or "overtimeout" => AttendanceType.Out,
        _ => null,
    };

    private static async Task<IResult> PostTaps(List<TapDto> items, HttpContext http, ServerDb db, TimeProvider clock, WriteGate gate, SyncNotifier sync)
    {
        var caller = Caller.Get(http);
        var agentId = caller.ApiKeyId!.Value;
        if (items.Count > Api.MaxEventsPageSize)
            return V2Results.Validation($"Bir so'rovda ko'pi bilan {Api.MaxEventsPageSize} ta tanish.");
        if (items.Any(t => string.IsNullOrWhiteSpace(t.TerminalSerial) || t.OccurredAt == default || t.EmployeeNo is null))
            return V2Results.Validation("Tanish ma'lumoti noto'g'ri.");

        var terminals = await db.Terminals.AsNoTracking().Where(t => t.InstallationId == caller.InstallationId).ToDictionaryAsync(t => t.Serial);
        var live = await LiveAgentsAsync(db, caller.InstallationId);
        foreach (var serial in items.Select(t => t.TerminalSerial.Trim()).Distinct())
        {
            if (!terminals.TryGetValue(serial, out var terminal))
                return V2Results.Validation($"Terminal ro'yxatda yo'q (avval PUT terminals): {serial}");
            if (OwnedByOther(terminal, agentId, live))
                return Owned(serial);
            if (terminal.DeviceId is null)
                return V2Results.Validation($"Terminal holati (DeviceId) hali yuborilmagan: {serial}");
        }

        // Tabel → xodim (v1 nusxa — agent ham shuni ko'radi). H1: faqat FAOL va Staff'da mavjud (faol) xodim. O'chirilgan (Staff'da yo'q) va
        // nofaol xodim snapshot'i tabelni SAQLAYDI (agent uni terminaldan o'chiradi), lekin tanishga mos kelmaydi — o'chirilganning tabeli
        // yangi xodimga berilsa, tanish faqat yangisiga tushadi. Bir tabelda bir nechta faol xodim — jim tanlanmaydi: Unknown (sanab log).
        // Staff umuman yo'q o'rnatma (0.2.0 dan yangilangan, hali v2 xodimi yo'q) — avvalgidek faol snapshot'lar.
        var staff = await db.Staff.AsNoTracking()
            .Where(e => EF.Property<Guid>(e, ServerDb.InstallationColumn) == caller.InstallationId)
            .Select(e => new { e.Id, e.IsActive }).ToListAsync();
        var activeStaff = staff.Where(e => e.IsActive).Select(e => e.Id).ToHashSet();
        var snapshots = await db.Employees.AsNoTracking().Where(e => e.InstallationId == caller.InstallationId && e.TabelNo != null && e.IsActive)
            .Select(e => new { e.EmployeeId, e.TabelNo, e.MaxShiftMinutes }).ToListAsync();
        if (staff.Count > 0)
            snapshots = snapshots.Where(s => activeStaff.Contains(s.EmployeeId)).ToList();
        var byTabel = new Dictionary<string, List<(Guid Id, int? MaxShift)>>(StringComparer.Ordinal);
        void Put(string key, (Guid Id, int? MaxShift) who)
        {
            if (!byTabel.TryGetValue(key, out var list))
                byTabel[key] = list = [];
            if (!list.Exists(x => x.Id == who.Id))
                list.Add(who);
        }
        foreach (var s in snapshots)
        {
            Put(s.TabelNo!.Trim(), (s.EmployeeId, s.MaxShiftMinutes));
            if (int.TryParse(s.TabelNo, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                Put("#" + n.ToString(CultureInfo.InvariantCulture), (s.EmployeeId, s.MaxShiftMinutes));
        }
        // Avval aynan yozuv (masalan «01»), bo'lmasa raqam bo'yicha («1»). Bir nechta — null (Ambiguous).
        List<(Guid Id, int? MaxShift)>? Candidates(string no)
        {
            var t = no.Trim();
            if (byTabel.TryGetValue(t, out var exact))
                return exact;
            return int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? byTabel.GetValueOrDefault("#" + n.ToString(CultureInfo.InvariantCulture)) : null;
        }
        (Guid Id, int? MaxShift)? Resolve(string no) => Candidates(no) is [var single] ? single : null;
        bool Ambiguous(string no) => Candidates(no) is { Count: > 1 };
        var ambiguous = 0;

        var accepted = new List<long>();
        var acceptedEmployees = new HashSet<Guid>(); // N3: qayta hisob shu xodimlar bo'yicha
        var duplicate = new List<long>();
        var unknown = new List<long>();
        var skipped = new List<long>();
        long lastSeq = 0;
        var now = clock.GetUtcNow();

        await gate.Lock.WaitAsync(); // Seq va A10 — yagona yozuvchi
        try
        {
            var ordered = items.OrderBy(t => t.OccurredAt.UtcTicks).ThenBy(t => t.SerialNo).ToList();
            var employeeIds = ordered.Select(t => Resolve(t.EmployeeNo)?.Id).OfType<Guid>().Distinct().ToList();
            var from = ordered[0].OccurredAt.AddDays(-2).ToUniversalTime(); // PostgreSQL timestamptz — faqat UTC offset
            var to = (ordered[^1].OccurredAt + Domain.AttendanceRules.DuplicateTapWindow).ToUniversalTime();
            var events = employeeIds.Count == 0
                ? []
                : await db.Events.AsNoTracking()
                    .Where(e => e.InstallationId == caller.InstallationId && employeeIds.Contains(e.EmployeeId) && e.OccurredAtUtc >= from && e.OccurredAtUtc <= to)
                    .ToListAsync();
            var domain = events.Select(PayrollWorkspace.ToDomain).ToList();

            var serials = ordered.Select(t => t.TerminalSerial.Trim()).Distinct().ToList();
            var serialNos = ordered.Select(t => t.SerialNo).Distinct().ToList();
            var seen = (await db.TerminalTaps.AsNoTracking()
                    .Where(t => t.InstallationId == caller.InstallationId && serials.Contains(t.TerminalSerial) && serialNos.Contains(t.SerialNo))
                    .Select(t => new { t.TerminalSerial, t.SerialNo, t.OccurredAt }).ToListAsync())
                .Select(t => (t.TerminalSerial, t.SerialNo, t.OccurredAt.UtcTicks)).ToHashSet();

            foreach (var tap in ordered)
            {
                var serial = tap.TerminalSerial.Trim();
                if (!seen.Add((serial, tap.SerialNo, tap.OccurredAt.UtcTicks)))
                {
                    duplicate.Add(tap.SerialNo);
                    continue;
                }
                if (!tap.FaceOk)
                {
                    seen.Remove((serial, tap.SerialNo, tap.OccurredAt.UtcTicks)); // davomat faqat yuz bilan — yozilmaydi
                    skipped.Add(tap.SerialNo);
                    continue;
                }
                if (Resolve(tap.EmployeeNo) is not { } employee)
                {
                    seen.Remove((serial, tap.SerialNo, tap.OccurredAt.UtcTicks)); // yozilmaydi: xodim keyin qo'shilsa qayta yuboriladi
                    unknown.Add(tap.SerialNo);
                    if (Ambiguous(tap.EmployeeNo))
                        ambiguous++;
                    continue;
                }
                var terminal = terminals[serial];
                var row = new TerminalTap
                {
                    InstallationId = caller.InstallationId,
                    TerminalSerial = serial,
                    SerialNo = tap.SerialNo,
                    OccurredAt = tap.OccurredAt,
                    EmployeeNo = Clip(tap.EmployeeNo, 32) ?? "",
                    ButtonStatus = Clip(tap.ButtonStatus, 32),
                    ReceivedAt = now,
                };
                db.TerminalTaps.Add(row);

                // O'tish davri: eski agent shu tanishni v1 voqea (o'sha qurilma, xodim, vaqt) sifatida yozgan — takror
                if (domain.FirstOrDefault(e => e.EmployeeId == employee.Id && e.DeviceId == terminal.DeviceId && e.OccurredAt.UtcTicks == tap.OccurredAt.UtcTicks) is { } legacy)
                {
                    row.Result = TapResult.Legacy;
                    row.EventId = legacy.Id;
                    duplicate.Add(tap.SerialNo);
                    continue;
                }

                // F1: tur tanlanadigan yo'l (avtomatik; tugma rejimida tugma bosilmagan) — 2 daqiqa ichida xodimning har qanday voqeasi bor
                // bo'lsa tanish o'tkaziladi (ikkinchi tanish «Ketdi» bo'lib qolmasin). Kirish/Chiqish rejimi va bosilgan tugma — A10 (bir tur).
                if ((terminal.Mode == TerminalMode.Auto || (terminal.Mode == TerminalMode.Button && FromButton(tap.ButtonStatus) is null))
                    && Domain.AttendanceRules.FindRecentEvent(domain, employee.Id, tap.OccurredAt) is { } recent)
                {
                    row.Result = TapResult.Skipped;
                    row.EventId = recent.Id;
                    skipped.Add(tap.SerialNo);
                    continue;
                }
                var type = Decide(terminal.Mode, tap, employee.Id, employee.MaxShift, domain);
                if (Domain.AttendanceRules.FindDuplicateTap(domain, employee.Id, type == AttendanceType.In ? Domain.AttendanceEventType.In : Domain.AttendanceEventType.Out,
                        tap.OccurredAt) is { } near)
                {
                    row.Result = TapResult.Skipped; // A10 — manbalar orasida ham
                    row.EventId = near.Id;
                    skipped.Add(tap.SerialNo);
                    continue;
                }

                lastSeq = await Endpoints.NextSeqAsync(db);
                var ev = new AttendanceEvent
                {
                    Seq = lastSeq,
                    Id = TapEventId(caller.InstallationId, serial, tap.SerialNo, tap.OccurredAt),
                    InstallationId = caller.InstallationId,
                    EmployeeId = employee.Id,
                    Type = type,
                    OccurredAt = tap.OccurredAt,
                    DeviceId = terminal.DeviceId,
                    ReceivedAt = now,
                };
                db.Events.Add(ev);
                domain.Add(PayrollWorkspace.ToDomain(ev));
                row.Result = TapResult.Accepted;
                row.EventId = ev.Id;
                accepted.Add(tap.SerialNo);
                acceptedEmployees.Add(employee.Id);
            }
            await db.SaveChangesAsync();
        }
        finally
        {
            gate.Lock.Release();
        }

        if (ambiguous > 0) // faqat son — ism va tabel yozilmaydi
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Oylik.Server.TerminalTaps")
                .LogWarning("{Count} ta tanish olinmadi: tabel bir nechta faol xodimda (Unknown) — xodimlar tabelini tekshiring", ambiguous);
        if (accepted.Count > 0)
        {
            sync.Nudge(caller.InstallationId, SyncTopic.Events, lastSeq);
            await PayrollWorkspace.RefreshAfterIngestAsync(http.RequestServices, caller.InstallationId, acceptedEmployees); // B4 (2a), N3: qatorlar + Nudge(Payroll)
        }
        return Results.Ok(new PostTapsResponse(accepted, duplicate, unknown, skipped));
    }

    /// <summary>
    /// Rejim bo'yicha tur (reja §2.2): tugma — xodim bosgani (yo'q bo'lsa avtomatik); avtomatik — oxirgi voqea barcha manbalar bo'yicha
    /// (A1 tartibi, bekor qilinganlar hisobga olinmaydi): Out yoki yo'q → In, aks holda Out; faqat kirish/chiqish.
    /// </summary>
    private static AttendanceType Decide(TerminalMode mode, TapDto tap, Guid employeeId, int? maxShiftMinutes, IEnumerable<Domain.AttendanceEvent> events)
    {
        switch (mode)
        {
            case TerminalMode.In:
                return AttendanceType.In;
            case TerminalMode.Out:
                return AttendanceType.Out;
            case TerminalMode.Button when FromButton(tap.ButtonStatus) is { } pressed:
                return pressed;
        }
        var last = Domain.AttendanceRules.Ordered(events.Where(e => e.EmployeeId == employeeId && e.OccurredAt.UtcTicks < tap.OccurredAt.UtcTicks)).LastOrDefault();
        if (last is null || last.Type == Domain.AttendanceEventType.Out)
            return AttendanceType.In;
        // Ochiq In smena chegarasidan (A3: 16 soat yoki jadval smenasi + zaxira) eski — Ketdi unutilgan, bu yangi Keldi
        var limit = maxShiftMinutes is > 0 ? TimeSpan.FromMinutes(maxShiftMinutes.Value) : Domain.AttendanceRules.MaxShift;
        return tap.OccurredAt - last.OccurredAt > limit ? AttendanceType.In : AttendanceType.Out;
    }
}
