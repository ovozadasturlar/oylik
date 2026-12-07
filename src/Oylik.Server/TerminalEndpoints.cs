using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;

namespace Oylik.Server;

/// <summary>
/// Bosqich 5 (reja-zanjir): terminal buyruqlari navbati (desktop beradi → agent bajaradi → natija desktopga), agent yozadigan
/// terminal holati va xodim yuz rasmlari. Desktop terminalga to'g'ridan-to'g'ri ulanmaydi.
/// </summary>
public static class TerminalEndpoints
{
    /// <summary>Yuz rasmi / buyruq natijasi chegarasi (JPEG, base64 dan keyin).</summary>
    public const int MaxBlobBytes = 1024 * 1024;

    /// <summary>Desktop <c>since</c>siz so'raganda — oxirgi shuncha buyruq.</summary>
    public const int RecentCommands = 50;

    /// <summary>Running holatda shundan uzoq qolgan buyruq — agent javob bermadi (Failed).</summary>
    public static readonly TimeSpan RunningTimeout = TimeSpan.FromMinutes(10);

    /// <summary>CaptureFace bajarilmasa shundan keyin Failed — desktop 60 s kutib bo'lgan, kamera keyin bekorga yonmasin.</summary>
    public static readonly TimeSpan CaptureExpiry = 2 * Api.CaptureFaceTimeout;

    public static void Map(WebApplication app)
    {
        // v1 desktop buyruqlari: LegacyDesktopSync=false (o'tkazilgan) bo'lsa 426; agent uchun o'zgarmaydi
        var legacy = new LegacyDesktopGate();
        app.MapPost(Api.Routes.TerminalCommands, CreateCommand).RequireCaller(CallerKind.Desktop).AddEndpointFilter(legacy).WithBodyLimit(BodyLimits.Face)
            .AddEndpointFilter(new DesktopUserGate(AuthExtensions.DeviceManagers));
        app.MapGet(Api.Routes.TerminalCommands, GetCommands).RequireCaller(CallerKind.Desktop | CallerKind.Agent).AddEndpointFilter(legacy)
            .AddEndpointFilter(new DesktopUserGate(AuthExtensions.DeviceManagers));
        app.MapPost("/api/terminal/commands/{id:guid}/result", PostResult).RequireCaller(CallerKind.Agent).WithBodyLimit(BodyLimits.Face);

        // v2 (docs/api-v2.md §6): desktopdan faqat UploadFace (Admin/Buxgalter); navbat va natija — agent kaliti
        V2.V2AuthExtensions.RequireUser(app.MapPost(Contracts.V2.ApiV2.Routes.TerminalCommands, CreateCommandV2), V2.PayrollEndpoints.Writers)
            .WithBodyLimit(BodyLimits.Face);
        app.MapGet(Contracts.V2.ApiV2.Routes.TerminalCommands, GetCommands).RequireCaller(CallerKind.Agent);
        app.MapPost(Contracts.V2.ApiV2.Routes.TerminalCommands + "/{id:guid}/result", PostResult).RequireCaller(CallerKind.Agent).WithBodyLimit(BodyLimits.Face);
        app.MapPut(Api.Routes.TerminalStatus, PutStatus).RequireCaller(CallerKind.Agent).WithBodyLimit(BodyLimits.TerminalStatus);
        app.MapGet(Api.Routes.TerminalStatus, GetStatus).RequireCallerWithDesktopUser(CallerKind.Desktop);
        app.MapGet("/api/employees/{id:guid}/face", GetFace).RequireCallerWithDesktopUser(CallerKind.Desktop | CallerKind.Agent);
        app.MapPut("/api/employees/{id:guid}/face", PutFace).RequireCallerWithDesktopUser(CallerKind.Desktop | CallerKind.Agent).WithBodyLimit(BodyLimits.Face);
    }

    private static IResult Problem(int status, string title) => Results.Problem(statusCode: status, title: title);

    private static bool NeedsEmployee(TerminalCommandType t) =>
        t is TerminalCommandType.CaptureFace or TerminalCommandType.UploadFace or TerminalCommandType.DeleteUser;

    /// <summary>Base64 → bayt (bo'sh/xato/katta — null).</summary>
    private static byte[]? Decode(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;
        var buffer = new byte[base64.Length * 3 / 4 + 3];
        return Convert.TryFromBase64String(base64.Trim(), buffer, out var n) && n is > 0 and <= MaxBlobBytes ? buffer[..n] : null;
    }

    internal static bool IsJpeg(byte[] bytes) => bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8;

    private static TerminalCommandDto ToDto(TerminalCommand c, bool forAgent) => new(
        c.Id, c.Type, c.EmployeeId, c.Status, c.CreatedAt, c.FinishedAt, c.Error,
        ResultBase64: !forAgent && c.Result is { } r ? Convert.ToBase64String(r) : null,
        PayloadBase64: forAgent && c.Payload is { } p ? Convert.ToBase64String(p) : null,
        UpdatedAt: c.UpdatedAt,
        TargetAgentId: c.TargetAgentId);

    // ---------- Buyruqlar ----------

    private static async Task<IResult> CreateCommand(CreateTerminalCommandRequest req, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var (command, error) = await CreateCoreAsync(Caller.Get(http).InstallationId, req, db, clock, sync);
        return command is null ? Problem(StatusCodes.Status400BadRequest, error!) : Results.Ok(ToDto(command, forAgent: false));
    }

    /// <summary>v2: yuz rasmini hamma terminalga tarqatish (UploadFace); boshqa buyruqlar — agent tray UI'da.</summary>
    private static async Task<IResult> CreateCommandV2(CreateTerminalCommandRequest req, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        if (req.Type != TerminalCommandType.UploadFace)
            return V2.V2Results.Validation("Bu buyruq agentda bajariladi (desktopdan faqat yuz rasmini yuklash).");
        var caller = V2.V2Caller.Get(http);
        var (command, error) = await CreateCoreAsync(caller.InstallationId, req, db, clock, sync,
            c => V2.V2Audit.Add(db, caller, c.CreatedAt, "TerminalCommand", c.Id, "UploadFace", null, $"{c.Payload!.Length} bayt", employeeId: c.EmployeeId));
        return command is null ? V2.V2Results.Validation(error!) : Results.Ok(ToDto(command, forAgent: false));
    }

    private static async Task<(TerminalCommand? Command, string? Error)> CreateCoreAsync(Guid installationId, CreateTerminalCommandRequest req,
        ServerDb db, TimeProvider clock, SyncNotifier sync, Action<TerminalCommand>? audit = null)
    {
        if (!Enum.IsDefined(req.Type))
            return (null, "Buyruq turi noto'g'ri.");
        if (NeedsEmployee(req.Type))
        {
            if (req.EmployeeId is not { } employeeId
                || !await db.Employees.AnyAsync(e => e.InstallationId == installationId && e.EmployeeId == employeeId))
                return (null, "Xodim topilmadi.");
        }
        if (req.TargetAgentId is { } target
            && !await db.ApiKeys.AnyAsync(k => k.Id == target && k.InstallationId == installationId && k.Kind == ClientKind.Agent && k.RevokedAt == null))
            return (null, "Agent (terminal) topilmadi.");
        byte[]? payload = null;
        if (req.Type == TerminalCommandType.UploadFace)
        {
            payload = Decode(req.PayloadBase64);
            if (payload is null || !IsJpeg(payload))
                return (null, "Rasm (JPEG, 1 MB gacha) kerak.");
        }
        else if (req.Type == TerminalCommandType.SetMode)
        {
            payload = Decode(req.PayloadBase64);
            if (payload is null || Encoding.UTF8.GetString(payload) is not ("true" or "false"))
                return (null, "Rejim qiymati \"true\" yoki \"false\" (base64) bo'lishi kerak.");
        }

        var now = clock.GetUtcNow();
        var command = new TerminalCommand
        {
            Id = Guid.NewGuid(),
            InstallationId = installationId,
            Type = req.Type,
            EmployeeId = NeedsEmployee(req.Type) ? req.EmployeeId : null,
            Payload = payload,
            Status = TerminalCommandStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
            TargetAgentId = req.TargetAgentId,
        };
        db.TerminalCommands.Add(command);
        audit?.Invoke(command);
        await db.SaveChangesAsync();
        sync.Nudge(installationId, SyncTopic.Commands);
        return (command, null);
    }

    /// <summary>
    /// Agent: Pending buyruqlar (yaratilish tartibida) — olinganda Running bo'ladi, Payload bilan. Desktop: <paramref name="since"/>
    /// dan keyin holati o'zgarganlar (berilmasa — oxirgi <see cref="RecentCommands"/>), natija bilan.
    /// </summary>
    private static async Task<IResult> GetCommands(DateTimeOffset? since, bool? pending, HttpContext http, ServerDb db, TimeProvider clock,
        WriteGate gate, SyncNotifier sync)
    {
        var caller = Caller.Get(http);
        var now = clock.GetUtcNow();
        await gate.Lock.WaitAsync(); // ikki so'rov bir buyruqni ikki marta olmasin
        try
        {
            var expired = await ExpireAsync(db, caller.InstallationId, now);
            if (expired)
                await db.SaveChangesAsync(); // quyidagi so'rov bazadan o'qiydi — eskirganlar Pending bo'lib qaytmasin
            if (caller.IsAgent)
            {
                var me = caller.ApiKeyId;
                var due = await db.TerminalCommands
                    .Where(c => c.InstallationId == caller.InstallationId && c.Status == TerminalCommandStatus.Pending
                                && (c.TargetAgentId == null || c.TargetAgentId == me)) // boshqa zavod terminaliniki — olinmaydi
                    .ToListAsync();
                due = due.OrderBy(c => c.CreatedAt).ToList();
                foreach (var c in due)
                {
                    c.Status = TerminalCommandStatus.Running;
                    c.TakenByAgentId = me;
                    c.StartedAt = now;
                    c.UpdatedAt = now;
                }
                await db.SaveChangesAsync();
                if (due.Count > 0 || expired)
                    sync.Nudge(caller.InstallationId, SyncTopic.Commands); // desktop «bajarilmoqda» ni ko'rsin
                return Results.Ok(due.Select(c => ToDto(c, forAgent: true)).ToList());
            }

            var query = db.TerminalCommands.AsNoTracking().Where(c => c.InstallationId == caller.InstallationId);
            List<TerminalCommand> list;
            if (since is { } s)
            {
                var from = new DateTimeOffset(s.UtcTicks, TimeSpan.Zero);
                list = await query.Where(c => c.UpdatedAt >= from).ToListAsync();
            }
            else
                list = await query.OrderByDescending(c => c.CreatedAt).Take(RecentCommands).ToListAsync();
            return Results.Ok(list.OrderBy(c => c.CreatedAt).Select(c => ToDto(c, forAgent: false)).ToList());
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    /// <summary>Muddati o'tgan buyruqlar → Failed (dangasa — har so'rovda). true — biror narsa o'zgardi.</summary>
    private static async Task<bool> ExpireAsync(ServerDb db, Guid installationId, DateTimeOffset now)
    {
        var open = await db.TerminalCommands
            .Where(c => c.InstallationId == installationId
                        && (c.Status == TerminalCommandStatus.Pending || c.Status == TerminalCommandStatus.Running))
            .ToListAsync();
        var changed = false;
        foreach (var c in open)
        {
            string? reason =
                c.Type == TerminalCommandType.CaptureFace && now - c.CreatedAt > CaptureExpiry ? "Vaqt tugadi (yuz olinmadi)."
                : c.Status == TerminalCommandStatus.Running && c.StartedAt is { } started && now - started > RunningTimeout
                    ? "Agent javob bermadi."
                : null;
            if (reason is null)
                continue;
            c.Status = TerminalCommandStatus.Failed;
            c.Error = reason;
            c.FinishedAt = now;
            c.UpdatedAt = now;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Agent natijasi: Error null — Done, aks holda Failed. CaptureFace (natija) / UploadFace (payload) Done bo'lsa — yuz serverda
    /// saqlanadi. Tugagan buyruqqa takror natija — o'zgarishsiz (idempotent).
    /// </summary>
    private static async Task<IResult> PostResult(Guid id, TerminalCommandResultRequest req, HttpContext http, ServerDb db, TimeProvider clock,
        WriteGate gate, SyncNotifier sync)
    {
        var caller = Caller.Get(http);
        await gate.Lock.WaitAsync();
        try
        {
            var c = await db.TerminalCommands.FirstOrDefaultAsync(x => x.Id == id && x.InstallationId == caller.InstallationId);
            if (c is null || (c.TakenByAgentId is { } taker && taker != caller.ApiKeyId))
                return Problem(StatusCodes.Status404NotFound, "Buyruq topilmadi."); // boshqa agent olgan buyruq
            if (c.Status is TerminalCommandStatus.Done or TerminalCommandStatus.Failed)
                return Results.Ok(ToDto(c, forAgent: true));

            var now = clock.GetUtcNow();
            byte[]? result = null;
            var error = string.IsNullOrWhiteSpace(req.Error) ? null : req.Error.Trim();
            if (error is null && c.Type == TerminalCommandType.CaptureFace)
            {
                result = Decode(req.ResultBase64);
                if (result is null || !IsJpeg(result))
                    error = "Terminal rasm qaytarmadi.";
            }
            if (error?.Length > 500)
                error = error[..500];

            c.Status = error is null ? TerminalCommandStatus.Done : TerminalCommandStatus.Failed;
            c.Error = error;
            c.Result = result;
            c.FinishedAt = now;
            c.UpdatedAt = now;
            c.StartedAt ??= now;

            var face = c.Status == TerminalCommandStatus.Done && c.EmployeeId is { } employeeId
                ? c.Type switch
                {
                    TerminalCommandType.CaptureFace => result,
                    TerminalCommandType.UploadFace => c.Payload,
                    _ => null,
                }
                : null;
            if (face is not null)
                await UpsertFaceAsync(db, caller.InstallationId, c.EmployeeId!.Value, face, now);
            await db.SaveChangesAsync();
            sync.Nudge(caller.InstallationId, SyncTopic.Commands);
            return Results.Ok(ToDto(c, forAgent: true));
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    // ---------- Terminal holati ----------

    private static async Task<IResult> PutStatus(TerminalStatusDto status, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var caller = Caller.Get(http);
        if (status.FacedTabels is null || status.FacedTabels.Count > 100_000 || (status.AgentName ?? "").Length > 200)
            return Problem(StatusCodes.Status400BadRequest, "Holat ma'lumoti noto'g'ri.");
        var now = clock.GetUtcNow();
        var agentId = caller.ApiKeyId!.Value;
        var stored = status with { ReportedAt = now, AgentId = agentId };
        var json = JsonSerializer.Serialize(stored, Api.Json);
        var record = await db.TerminalStatuses.FirstOrDefaultAsync(s => s.InstallationId == caller.InstallationId && s.AgentId == agentId);
        if (record is null)
            db.TerminalStatuses.Add(new TerminalStatusRecord { InstallationId = caller.InstallationId, AgentId = agentId, Json = json, ReportedAt = now });
        else
        {
            record.Json = json;
            record.ReportedAt = now;
        }
        await db.SaveChangesAsync();
        sync.Nudge(caller.InstallationId, SyncTopic.Terminal);
        return Results.Ok(stored);
    }

    /// <summary>Har agent (terminal) holati — agent nomi bo'yicha; hech kim yozmagan bo'lsa — bo'sh ro'yxat.</summary>
    private static async Task<IResult> GetStatus(HttpContext http, ServerDb db)
    {
        var caller = Caller.Get(http);
        var records = await db.TerminalStatuses.AsNoTracking().Where(s => s.InstallationId == caller.InstallationId).ToListAsync();
        var list = records
            .Select(r => JsonSerializer.Deserialize<TerminalStatusDto>(r.Json, Api.Json)! with { AgentId = r.AgentId })
            .OrderBy(s => s.AgentName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return Results.Ok(list);
    }

    // ---------- Yuz rasmlari ----------

    private static async Task<IResult> GetFace(Guid id, HttpContext http, ServerDb db)
    {
        var caller = Caller.Get(http);
        var face = await db.EmployeeFaces.AsNoTracking().FirstOrDefaultAsync(f => f.InstallationId == caller.InstallationId && f.EmployeeId == id);
        return face is null
            ? Problem(StatusCodes.Status404NotFound, "Yuz rasmi yo'q.")
            : Results.Ok(new EmployeeFaceDto(face.EmployeeId, Convert.ToBase64String(face.Jpeg), face.UpdatedAt));
    }

    /// <summary>
    /// Desktop — yuzni yozadi (ustiga ham). Agent (terminal → server yuz importi, tiklash) — faqat serverda shu xodim yuzi
    /// YO'Q bo'lsa saqlaydi; bor bo'lsa ustiga yozilmaydi: 200 + serverdagi MAVJUD yuz (UpdatedAt eski) qaytadi — «o'zgarmadi».
    /// </summary>
    private static async Task<IResult> PutFace(Guid id, EmployeeFaceDto dto, HttpContext http, ServerDb db, TimeProvider clock)
    {
        var caller = Caller.Get(http);
        if (dto.EmployeeId != id)
            return Problem(StatusCodes.Status400BadRequest, "Xodim Id mos emas.");
        if (Decode(dto.JpegBase64) is not { } jpeg || !IsJpeg(jpeg))
            return Problem(StatusCodes.Status400BadRequest, "Rasm (JPEG, 1 MB gacha) kerak.");
        if (!await db.Employees.AnyAsync(e => e.InstallationId == caller.InstallationId && e.EmployeeId == id))
            return Problem(StatusCodes.Status404NotFound, "Xodim topilmadi.");
        if (caller.IsAgent
            && await db.EmployeeFaces.AsNoTracking().FirstOrDefaultAsync(f => f.InstallationId == caller.InstallationId && f.EmployeeId == id) is { } kept)
            return Results.Ok(new EmployeeFaceDto(id, Convert.ToBase64String(kept.Jpeg), kept.UpdatedAt));
        var now = clock.GetUtcNow();
        await UpsertFaceAsync(db, caller.InstallationId, id, jpeg, now);
        await db.SaveChangesAsync();
        return Results.Ok(new EmployeeFaceDto(id, Convert.ToBase64String(jpeg), now));
    }

    internal static async Task UpsertFaceAsync(ServerDb db, Guid installationId, Guid employeeId, byte[] jpeg, DateTimeOffset now)
    {
        var face = db.EmployeeFaces.Local.FirstOrDefault(f => f.InstallationId == installationId && f.EmployeeId == employeeId)
                   ?? await db.EmployeeFaces.FirstOrDefaultAsync(f => f.InstallationId == installationId && f.EmployeeId == employeeId);
        if (face is null)
            db.EmployeeFaces.Add(new EmployeeFace { InstallationId = installationId, EmployeeId = employeeId, Jpeg = jpeg, UpdatedAt = now });
        else
        {
            face.Jpeg = jpeg;
            face.UpdatedAt = now;
        }
    }
}
