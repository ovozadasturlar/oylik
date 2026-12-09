using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Oylik.Contracts;

namespace Oylik.Server;

public sealed class ServerOptions
{
    /// <summary>
    /// Yangi o'rnatma ro'yxatdan o'tishi (va hisobsiz o'rnatmada bootstrap) uchun kalit. Bo'sh yoki
    /// <see cref="MinRegistrationKeyLength"/> dan qisqa bo'lsa ro'yxatdan o'tish YOPIQ (B4 1d — qisqa kalitni taxmin qilish oson).
    /// </summary>
    public string RegistrationKey { get; set; } = "";

    public const int MinRegistrationKeyLength = 32;

    /// <summary>Amaldagi ro'yxat kaliti: yetarli uzun bo'lsa o'zi, aks holda null (ro'yxat yopiq).</summary>
    public string? EffectiveRegistrationKey => RegistrationKey.Length >= MinRegistrationKeyLength ? RegistrationKey : null;

    /// <summary>Ro'yxat kaliti bilan chaqiriladigan yo'llar (ro'yxat, bootstrap) — barcha IP'lar bo'yicha daqiqasiga jami urinish.</summary>
    public int RegistrationGlobalPermitsPerMinute { get; set; } = 30;

    /// <summary>
    /// Bosqich 7: eski (v1) desktop sinxroni — xodimlar PUT/GET, voqealar POST/GET desktop kaliti bilan. Sukut <c>false</c> (B4 xavfsizlik:
    /// desktop kaliti sessiyasiz/rolsiz yozmasin): desktop kaliti → 426 PROTOCOL_MISMATCH («Dastur yangilansin»); telefon va agent
    /// o'zgarmaydi. Faqat ongli ravishda (eski exe bilan o'tish davri) <c>Oylik__LegacyDesktopSync=true</c>.
    /// </summary>
    public bool LegacyDesktopSync { get; set; }

    /// <summary>Bosqich 7: davomat/oylik hisobidagi mahalliy vaqt (IANA yoki Windows Id). Topilmasa — +05:00.</summary>
    public string TimeZone { get; set; } = "Asia/Tashkent";
}

/// <summary><see cref="ServerOptions.LegacyDesktopSync"/> o'chiq bo'lsa — desktop kalitiga 426. RequireCaller'dan keyin qo'yiladi.</summary>
public sealed class LegacyDesktopGate : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var options = http.RequestServices.GetRequiredService<IOptions<ServerOptions>>().Value;
        if (!options.LegacyDesktopSync && Caller.Get(http) is { IsDevice: false, IsAgent: false })
            return ValueTask.FromResult<object?>(V2.V2Results.Problem(StatusCodes.Status426UpgradeRequired, Contracts.V2.ProblemCodes.ProtocolMismatch,
                "Dastur yangilansin — server yangi protokolda (v2)."));
        return next(context);
    }
}

/// <summary>Seq qiymatlarini ketma-ket berish uchun yozuvlarni navbatga qo'yadi (SQLite bitta yozuvchi).</summary>
public sealed class WriteGate
{
    public SemaphoreSlim Lock { get; } = new(1, 1);
}

public static class Endpoints
{
    public const int MaxNameLength = 100;
    public const int MaxTabelNoLength = 16;
    public const int MaxReasonLength = 200;
    /// <summary>
    /// B4 (1f): anonim yo'llar (ro'yxat, juftlash, ulanish, login, bootstrap) va autentifikatsiyagacha o'qiladigan tanalar uchun limit —
    /// so'rovlar kichik (JSON'da bir necha maydon); kattasi 413, server uni o'qimaydi/tahlil qilmaydi.
    /// </summary>
    public const long AnonymousMaxBodyBytes = 64 * 1024;

    /// <summary>B4 (1d): ro'yxat kaliti bilan yo'llar (POST /api/installations, admin/bootstrap) — IP bo'yicha.</summary>
    public const string RegistrationRateLimitPolicy = "registration";

    public static void Map(WebApplication app)
    {
        app.MapGet(Api.Routes.Health, (TimeProvider clock, ServerInfo info, IOptions<ServerHostOptions> host) =>
            new HealthResponse("ok", clock.GetUtcNow(), typeof(Endpoints).Assembly.GetName().Version?.ToString(3) ?? "0",
                info.ServerId, host.Value.LanPort, Contracts.V2.ApiV2.Protocol));

        app.MapPost(Api.Routes.Installations, RegisterInstallation)
            .RequireRegistrationLimits().WithAnonymousBodyLimit();
        app.MapPost("/api/installations/{id:guid}/pairing-codes", CreatePairingCode).RequireCallerWithDesktopUser(CallerKind.Desktop);
        app.MapPost(Api.Routes.PairDevice, PairDevice).WithAnonymousBodyLimit(); // B4 (N1): limit — handler ichida (CodeAttemptLimiter)
        app.MapPost("/api/installations/{id:guid}/join-codes", CreateJoinCode).RequireCallerWithDesktopUser(CallerKind.Desktop, AuthExtensions.JoinCodeIssuers);
        app.MapPost(Api.Routes.JoinInstallation, JoinInstallation).WithAnonymousBodyLimit();
        app.MapGet(Api.Routes.Devices, ListDevices).RequireCallerWithDesktopUser(CallerKind.Desktop);
        app.MapPost("/api/devices/{id:guid}/deactivate", DeactivateDevice).RequireCallerWithDesktopUser(CallerKind.Desktop);

        // Bosqich 5: agent kaliti — employees GET, PUT (faqat yangi tabel), events POST; qolganlari 403.
        var legacy = new LegacyDesktopGate();
        app.MapPut(Api.Routes.Employees, PutEmployees).RequireCaller(CallerKind.Desktop | CallerKind.Agent).AddEndpointFilter(legacy)
            .WithBodyLimit(BodyLimits.Employees);
        app.MapGet(Api.Routes.Employees, GetEmployees).RequireCaller(CallerKind.Any | CallerKind.Agent).AddEndpointFilter(legacy);

        app.MapPost(Api.Routes.Events, PostEvents).RequireCaller(CallerKind.Any | CallerKind.Agent).AddEndpointFilter(legacy)
            .WithBodyLimit(BodyLimits.Batch); // telefon paketi (500) × 4 dan katta — telefon 413 olmaydi
        app.MapPost("/api/attendance/events/{id:guid}/void", VoidEvent).RequireCaller(CallerKind.Any).AddEndpointFilter(legacy);
        app.MapGet(Api.Routes.Events, GetEvents).RequireCaller(CallerKind.Any).AddEndpointFilter(legacy);

        TerminalEndpoints.Map(app);
        V2.AuthEndpoints.Map(app);
        V2.PayrollEndpoints.Map(app);
        V2.EmployeeEndpoints.Map(app);
        V2.AttendanceEndpoints.Map(app);
        V2.TerminalV2Endpoints.Map(app);
        V2.LegacyImportEndpoints.Map(app);
        V2.AdminKeyEndpoints.Map(app);
    }

    private static IResult Problem(int status, string title) => Results.Problem(statusCode: status, title: title);

    // ---------- O'rnatma ----------

    /// <summary>
    /// Yangi o'rnatma. B4 (1g): InstallationId serverda bor bo'lsa — 409 + audit, kalit BERILMAYDI (ro'yxat kaliti mavjud o'rnatmani
    /// egallay olmaydi). Tiklash faqat server operatoridan: <c>admin join-code --installation &lt;id&gt; --kind desktop</c> (AdminCli).
    /// </summary>
    private static async Task<IResult> RegisterInstallation(
        RegisterInstallationRequest req, HttpContext http, ServerDb db, IOptions<ServerOptions> options, TimeProvider clock, ILoggerFactory logs)
    {
        var expected = options.Value.EffectiveRegistrationKey;
        if (expected is null || !Secrets.FixedTimeEquals(req.RegistrationKey ?? "", expected))
            return Problem(StatusCodes.Status403Forbidden, "Ro'yxatdan o'tish kaliti noto'g'ri.");
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Trim().Length > 200)
            return Problem(StatusCodes.Status400BadRequest, "Nom noto'g'ri.");

        var id = req.InstallationId is { } given && given != Guid.Empty ? given : Guid.NewGuid();
        var apiKey = Secrets.NewToken();
        var now = clock.GetUtcNow();
        if (await db.Installations.AnyAsync(i => i.Id == id))
        {
            db.AuditLog.Add(new AuditRecord
            {
                InstallationId = id,
                At = now,
                IpAddress = http.Connection.RemoteIpAddress?.ToString(),
                Entity = "Installation",
                EntityId = id,
                Field = "RegisterRejected",
                Comment = "mavjud o'rnatmaga qayta ro'yxat (kalit berilmadi)",
            });
            await db.SaveChangesAsync();
            logs.CreateLogger("Oylik.Server.Installations").LogWarning(
                "Mavjud o'rnatmaga qayta ro'yxat rad etildi: {InstallationId}, IP {Ip}", id, http.Connection.RemoteIpAddress);
            return Problem(StatusCodes.Status409Conflict,
                "Bu o'rnatma serverda bor — ulanish kodini server operatoridan oling (admin join-code).");
        }

        db.Installations.Add(new Installation { Id = id, Name = req.Name.Trim(), CreatedAt = now });
        // Bosqich 7: boshlang'ich oylik ma'lumoti (sozlamalar, tarmoqlar, jadval namunalari) va admin hisobi — parol faqat javobda.
        var adminPassword = V2.InstallationSeed.Add(db, id, req.Name.Trim(), now);
        db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.NewGuid(),
            InstallationId = id,
            KeyHash = Secrets.Hash(apiKey),
            Name = req.Name.Trim(),
            SiteIndex = 0, // asosiy mashina — tabel 1..
            CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return Results.Ok(new RegisterInstallationResponse(id, apiKey, adminPassword));
    }

    // ---------- Ko'p-zavod: ulanish (Bosqich 3) ----------

    /// <summary>
    /// Ikkinchi mashina uchun ulanish kodi: 6 xona, 10 daqiqa, bir martalik. Telefon kodlaridan alohida jadval. B4 (1c): kalit turi
    /// (<see cref="CreateJoinCodeRequest.Kind"/>; tana yo'q — Desktop) kodga yoziladi.
    /// </summary>
    private static async Task<IResult> CreateJoinCode(Guid id, CreateJoinCodeRequest? req, HttpContext http, ServerDb db, TimeProvider clock)
    {
        var kind = req?.Kind ?? ClientKind.Desktop;
        if (kind is not (ClientKind.Desktop or ClientKind.Agent))
            return Problem(StatusCodes.Status400BadRequest, "Kod turi noto'g'ri.");
        var caller = Caller.Get(http);
        if (caller.InstallationId != id)
            return Problem(StatusCodes.Status403Forbidden, "Boshqa o'rnatma.");

        var now = clock.GetUtcNow();
        string code;
        do code = Secrets.NewPairingCode();
        while (await db.JoinCodes.AnyAsync(c => c.Code == code && c.InstallationId == id && c.UsedAt == null && c.ExpiresAt > now));

        var expiresAt = now + Api.PairingCodeLifetime;
        db.JoinCodes.Add(new JoinCode { Code = code, InstallationId = id, ExpiresAt = expiresAt, Kind = kind });
        await db.SaveChangesAsync();
        return Results.Ok(new JoinCodeResponse(code, expiresAt, kind));
    }

    /// <summary>
    /// Mavjud o'rnatmaga ulanish (kalitsiz, kod + InstallationId). Muvaffaqiyatda: kod ishlatilgan, JoinCount+1 (monoton),
    /// YANGI alohida ApiKey va shu mashinaning tabel diapazoni. Xatolar PairDevice kabi: 400/409/410 (+429 — limit).
    /// B4 (N1): limit InstallationId bo'yicha — o'rnatmaga daqiqasiga 5 kod tekshiruvi (kod tekshiruvidan OLDIN band qilinadi,
    /// muvaffaqiyatda qaytariladi), noma'lum o'rnatmalar — umumiy qo'pol chegara (<see cref="CodeAttemptLimiter"/>).
    /// 0.3.4: shu kompyuterdan qayta ulanish dublikat yaratmaydi — <see cref="ReplacedKeysAsync"/> eski kalitlarni bekor qiladi.
    /// </summary>
    private static async Task<IResult> JoinInstallation(JoinInstallationRequest req, HttpContext http, ServerDb db, TimeProvider clock,
        SyncNotifier sync, CodeAttemptLimiter limiter, HubConnections hub)
    {
        using var slot = limiter.TryEnter(); // parallel cheklov — DB'dan oldin (anonim to'lqin hovuzni to'ldirmasin)
        if (slot is null)
            return CodeAttemptLimiter.Busy(http);
        var name = (req.Name ?? "").Trim();
        if (name.Length is 0 or > 200)
            return Problem(StatusCodes.Status400BadRequest, "Nom noto'g'ri.");

        var installation = await db.Installations.FirstOrDefaultAsync(i => i.Id == req.InstallationId);
        if (installation is null) // kod jadvali so'ralmaydi; javob — noto'g'ri kod kabi (o'rnatma borligi bildirilmaydi)
            return limiter.TryUnknown(out var unknownRetry) ? Problem(StatusCodes.Status400BadRequest, "Kod noto'g'ri.") : CodeAttemptLimiter.Rejected(http, unknownRetry);
        // Atomik band qilish — kod so'rovidan OLDIN: parallel so'rovlar ham o'rnatma limiti ichida; xato javoblarda band qilish qoladi
        if (!limiter.TryReserve(CodeAttemptLimiter.JoinScope, installation.Id, out var attempt, out var retryAfter))
            return CodeAttemptLimiter.Rejected(http, retryAfter);

        var now = clock.GetUtcNow();
        var code = (req.Code ?? "").Trim();
        var candidates = await db.JoinCodes.Where(c => c.Code == code && c.InstallationId == installation.Id).ToListAsync();
        var match = candidates.FirstOrDefault(c => c.UsedAt == null && c.ExpiresAt > now);
        if (match is null)
        {
            return candidates.MaxBy(c => c.ExpiresAt) switch
            {
                null => Problem(StatusCodes.Status400BadRequest, "Kod noto'g'ri."),
                { UsedAt: not null } => Problem(StatusCodes.Status409Conflict, "Kod allaqachon ishlatilgan."),
                _ => Problem(StatusCodes.Status410Gone, "Kod muddati o'tgan."),
            };
        }
        // B4 (1c): tur kodniki — agent kodi bilan desktop kaliti (va aksincha) olinmaydi; kod ishlatilmaydi (to'g'ri mashina ola oladi)
        var kind = req.Kind == ClientKind.Agent ? ClientKind.Agent : ClientKind.Desktop;
        if (kind != match.Kind)
            return V2.V2Results.Problem(StatusCodes.Status400BadRequest, Contracts.V2.ProblemCodes.JoinKindMismatch, match.Kind == ClientKind.Agent
                ? "Bu kod agent uchun — kompyuter uchun kod yarating."
                : "Bu kod kompyuter uchun — agent uchun kod yarating.");

        match.UsedAt = now;
        var machineId = ValidMachineId(req.MachineId);
        var replaced = await ReplacedKeysAsync(db, installation.Id, kind, machineId, name, now);
        foreach (var old in replaced)
            db.AuditLog.Add(new AuditRecord
            {
                InstallationId = installation.Id,
                At = now,
                Machine = name,
                IpAddress = http.Connection.RemoteIpAddress?.ToString(),
                Entity = "ApiKey",
                EntityId = old.Id,
                Field = "Replaced",
                NewValue = V2.V2Audit.Clip($"{old.Name} ({old.Kind})"),
                Comment = "shu kompyuterdan qayta ulanish",
            });
        // Bosqich 5: agent xodim yaratmaydi (terminal raqamlari bilan import qiladi) — sayt/tabel diapazoni olmaydi (TabelBase 0).
        var siteIndex = 0;
        if (kind == ClientKind.Desktop)
        {
            installation.JoinCount++; // monoton: diapazon hech qachon qayta berilmaydi
            siteIndex = installation.JoinCount;
        }
        var apiKey = Secrets.NewToken();
        db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.NewGuid(),
            InstallationId = installation.Id,
            KeyHash = Secrets.Hash(apiKey),
            Name = name,
            SiteIndex = siteIndex,
            Kind = kind,
            CreatedAt = now,
            MachineId = machineId,
        });
        await db.SaveChangesAsync();
        limiter.Succeeded(attempt); // muvaffaqiyat sanalmaydi
        if (replaced.Count > 0)
        {
            hub.AbortKeys(replaced.Select(k => k.Id));
            sync.Nudge(installation.Id, SyncTopic.Users); // eski kalit sessiyalari yopildi — Admin oynasidagi sessiyalar
        }
        sync.Nudge(installation.Id, SyncTopic.Employees); // yangi zavod — umumiy ro'yxat (Bosqich 4)
        sync.Nudge(installation.Id, SyncTopic.Devices); // 0.3.4: desktop «Kompyuterlar» darhol yangilansin
        return Results.Ok(new JoinInstallationResponse(installation.Id, apiKey, kind == ClientKind.Agent ? 0 : ApiKey.TabelBaseOf(siteIndex)));
    }

    /// <summary>JOIN'dagi kompyuter identifikatori: faqat [0-9a-f], 1–64 belgi; aks holda null (kalit nom bo'yicha moslanadi).</summary>
    internal static string? ValidMachineId(string? value) =>
        value is { Length: > 0 and <= ApiKey.MachineIdMaxLength } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? value : null;

    /// <summary>
    /// 0.3.4: qayta ulanish eskisini almashtiradi — SHU o'rnatmadagi SHU turdagi faol kalitlar bekor qilinadi (AdminKeyEndpoints revoke
    /// bilan bir xil: RevokedAt, sessiyalari yopiladi; hub ulanishini chaqiruvchi uzadi): kompyuter identifikatori bir xil, yoki
    /// eski (identifikatorsiz) kalitning nomi bir xil (bo'sh joysiz, katta-kichik harfga qaramay). Boshqa o'rnatmalarga tegilmaydi —
    /// begona o'rnatma kodi bilan birovning kalitini bekor qilib bo'lmaydi. Bekor qilinganlar kuzatiladi — SaveChanges chaqiruvchida.
    /// </summary>
    private static async Task<List<ApiKey>> ReplacedKeysAsync(ServerDb db, Guid installationId, ClientKind kind, string? machineId,
        string name, DateTimeOffset now)
    {
        var active = await db.ApiKeys.AsNoTracking()
            .Where(k => k.InstallationId == installationId && k.Kind == kind && k.RevokedAt == null)
            .Select(k => new { k.Id, k.Name, k.MachineId }).ToListAsync();
        var ids = active.Where(k => (machineId is not null && k.MachineId == machineId)
                                    || (k.MachineId is null && string.Equals(k.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            .Select(k => k.Id).ToList();
        return ids.Count == 0 ? [] : await ApiKeyAuth.RevokeAsync(db, ids, now);
    }

    private static async Task<IResult> CreatePairingCode(Guid id, HttpContext http, ServerDb db, TimeProvider clock)
    {
        var caller = Caller.Get(http);
        if (caller.InstallationId != id)
            return Problem(StatusCodes.Status403Forbidden, "Boshqa o'rnatma.");

        var now = clock.GetUtcNow();
        string code;
        do code = Secrets.NewPairingCode();
        while (await db.PairingCodes.AnyAsync(c => c.Code == code && c.UsedAt == null && c.ExpiresAt > now)); // barcha o'rnatmalar bo'yicha unikal

        var expiresAt = now + Api.PairingCodeLifetime;
        db.PairingCodes.Add(new PairingCode { Code = code, InstallationId = id, ExpiresAt = expiresAt });
        await db.SaveChangesAsync();
        return Results.Ok(new PairingCodeResponse(code, expiresAt));
    }

    /// <summary>
    /// Bog'lash. InstallationId null bo'lsa (qo'lda kiritish) — o'rnatma faol kod bo'yicha topiladi. Kod bir martalik.
    /// B4 (N1): limit — InstallationId (QR'dan) bo'yicha: o'rnatmaga daqiqasiga 5 kod tekshiruvi (kod tekshiruvidan OLDIN band qilinadi,
    /// muvaffaqiyatda qaytariladi); noma'lum o'rnatma — umumiy qo'pol chegara; InstallationId'siz (qo'lda kiritish) — IP bo'yicha va
    /// umumiy chegara, har urinish (<see cref="CodeAttemptLimiter"/>).
    /// </summary>
    private static async Task<IResult> PairDevice(PairDeviceRequest req, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync,
        CodeAttemptLimiter limiter)
    {
        using var slot = limiter.TryEnter(); // parallel cheklov — DB'dan oldin (anonim to'lqin hovuzni to'ldirmasin)
        if (slot is null)
            return CodeAttemptLimiter.Busy(http);
        TimeSpan retryAfter;
        if (req.InstallationId is null && !limiter.TryManual(http.Connection.RemoteIpAddress?.ToString(), out retryAfter))
            return CodeAttemptLimiter.Rejected(http, retryAfter);
        if (string.IsNullOrWhiteSpace(req.DeviceName) || req.DeviceName.Trim().Length > MaxNameLength)
            return Problem(StatusCodes.Status400BadRequest, "Qurilma nomi noto'g'ri.");
        CodeAttemptLimiter.Reservation? attempt = null;
        if (req.InstallationId is { } target)
        {
            if (!await db.Installations.AnyAsync(i => i.Id == target))
                return limiter.TryUnknown(out retryAfter) ? Problem(StatusCodes.Status400BadRequest, "Kod noto'g'ri.") : CodeAttemptLimiter.Rejected(http, retryAfter);
            // Atomik band qilish — kod so'rovidan OLDIN: parallel so'rovlar ham o'rnatma limiti ichida; xato javoblarda band qilish qoladi
            if (!limiter.TryReserve(CodeAttemptLimiter.PairScope, target, out var reserved, out retryAfter))
                return CodeAttemptLimiter.Rejected(http, retryAfter);
            attempt = reserved;
        }

        var now = clock.GetUtcNow();
        var code = (req.Code ?? "").Trim();
        var query = db.PairingCodes.Where(c => c.Code == code);
        if (req.InstallationId is { } installationId)
            query = query.Where(c => c.InstallationId == installationId);
        var candidates = await query.ToListAsync();

        // Faol kod (faol kodlar global yagona). Bo'lmasa — oxirgisi bo'yicha sabab: ishlatilgan → 409, muddati o'tgan → 410;
        // topilmadi (yoki boshqa o'rnatmaniki) → 400. Telefon bularni farqlab ko'rsatadi.
        var match = candidates.FirstOrDefault(c => c.UsedAt == null && c.ExpiresAt > now);
        if (match is null)
        {
            return candidates.MaxBy(c => c.ExpiresAt) switch
            {
                null => Problem(StatusCodes.Status400BadRequest, "Kod noto'g'ri."),
                { UsedAt: not null } => Problem(StatusCodes.Status409Conflict, "Kod allaqachon ishlatilgan."),
                _ => Problem(StatusCodes.Status410Gone, "Kod muddati o'tgan."),
            };
        }

        match.UsedAt = now;
        // 0.3.5 (bitta telefon — bitta qator): shu telefondan qayta bog'lash YANGI qator ochmaydi — shu o'rnatmadagi o'sha qator qayta
        // bog'lanadi (yangi token, nom, PairedAt; faol bo'ladi; Id o'sha — voqealar DeviceId'si saqlanadi). Qator: avval apparat
        // identifikatori bo'yicha (faol yoki nofaol; bir nechta bo'lsa — eng so'nggi bog'langani), bo'lmasa telefondagi eski token
        // (PreviousToken) bo'yicha. Boshqa o'rnatmaning tokeni hisobga olinmaydi; terminal qatori hech qachon qayta bog'lanmaydi. Shu
        // telefonning qolgan faol qatorlari uziladi («Uzish» kabi, audit Device·Replaced). Nom bo'yicha moslanmaydi (ikki telefon bir xil nomda).
        var name = req.DeviceName.Trim();
        var hardwareId = ValidMachineId(req.HardwareId);
        var withHardware = hardwareId is null
            ? []
            : await db.Devices.Where(d => d.InstallationId == match.InstallationId && d.HardwareId == hardwareId).ToListAsync();
        var sameHardware = withHardware.Where(d => !TerminalDevices.IsTerminal(d)).ToList();
        Device? byToken = null;
        if (!string.IsNullOrWhiteSpace(req.PreviousToken))
        {
            var previousHash = Secrets.Hash(req.PreviousToken.Trim());
            byToken = await db.Devices.FirstOrDefaultAsync(d => d.InstallationId == match.InstallationId && d.TokenHash == previousHash);
            if (byToken is not null && TerminalDevices.IsTerminal(byToken)) // himoya: terminal TokenHash «terminal:…», xesh emas — mos kelmaydi
                byToken = null;
        }
        var rebind = sameHardware.OrderByDescending(d => d.PairedAt.UtcTicks).ThenBy(d => d.Id).FirstOrDefault() ?? byToken;
        AuditRecord DeviceAudit(Device d, string field, string? oldValue, string? newValue) => new()
        {
            InstallationId = match.InstallationId,
            At = now,
            Machine = name,
            IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            Entity = "Device",
            EntityId = d.Id,
            Field = field,
            OldValue = oldValue,
            NewValue = newValue,
            Comment = "shu telefondan qayta bog'lash",
        };
        foreach (var old in sameHardware.Append(byToken).OfType<Device>().Distinct().Where(d => d != rebind && d.IsActive))
        {
            old.IsActive = false;
            db.AuditLog.Add(DeviceAudit(old, "Replaced", null, V2.V2Audit.Clip(old.Name)));
        }

        var token = Secrets.NewToken();
        Device device;
        if (rebind is not null)
        {
            var oldName = rebind.Name;
            rebind.TokenHash = Secrets.Hash(token);
            rebind.Name = name;
            rebind.PairedAt = now;
            rebind.LastSeenAt = now;
            rebind.IsActive = true;
            // Eski token bo'yicha topilgan identifikatorsiz qator — identifikator yoziladi (o'rnatmada boshqa qatorda bo'lmasa)
            if (rebind.HardwareId is null && hardwareId is not null && withHardware.All(d => d.Id == rebind.Id))
                rebind.HardwareId = hardwareId;
            db.AuditLog.Add(DeviceAudit(rebind, "Rebound", oldName == name ? null : V2.V2Audit.Clip(oldName), V2.V2Audit.Clip(name)));
            device = rebind;
        }
        else
        {
            device = new Device
            {
                Id = Guid.NewGuid(),
                InstallationId = match.InstallationId,
                Name = name,
                TokenHash = Secrets.Hash(token),
                PairedAt = now,
                LastSeenAt = now,
                HardwareId = hardwareId,
            };
            db.Devices.Add(device);
        }
        await db.SaveChangesAsync();
        if (attempt is { } done)
            limiter.Succeeded(done); // muvaffaqiyat sanalmaydi
        sync.Nudge(device.InstallationId, SyncTopic.Devices);
        return Results.Ok(new PairDeviceResponse(device.Id, token, device.InstallationId));
    }

    private static async Task<IResult> ListDevices(HttpContext http, ServerDb db)
    {
        var caller = Caller.Get(http);
        var devices = await db.Devices.AsNoTracking()
            .Where(d => d.InstallationId == caller.InstallationId)
            .ToListAsync();
        return Results.Ok(devices
            .OrderBy(d => d.PairedAt)
            .Select(ToDto)
            .ToList());
    }

    /// <summary>0.3.5: terminal qatori (agent yaratgan yoki eski bazadan ko'chirishdagi «Terminal (ko'chirilgan)») — telefon emas.</summary>
    private static DeviceDto ToDto(Device d) => new(d.Id, d.Name, d.PairedAt, d.LastSeenAt, d.IsActive, TerminalDevices.IsTerminal(d));

    /// <summary>0.3.5: terminal qatorini telefon kabi uzib bo'lmaydi — u agentdan boshqariladi (uzish voqealarni to'xtatmas edi ham).</summary>
    public const string TerminalNotDeactivatable = "Terminal qurilmasini bu yerda uzib bo'lmaydi — u agent sozlamalarida (Terminallar) boshqariladi.";

    /// <summary>
    /// Telefonni uzish (token yaroqsiz). 0.3.5: haqiqatda faoldan uzilganda audit «Device · Deactivated» (kim, kompyuter, IP — sessiyadan).
    /// Shart bilan UPDATE: takror yoki parallel bosish ikkinchi yozuv bermaydi. Terminal qatori — 409 (audit yo'q).
    /// </summary>
    private static async Task<IResult> DeactivateDevice(Guid id, HttpContext http, ServerDb db, SyncNotifier sync, TimeProvider clock)
    {
        var caller = Caller.Get(http);
        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.InstallationId == caller.InstallationId);
        if (device is null)
            return Problem(StatusCodes.Status404NotFound, "Qurilma topilmadi.");
        if (TerminalDevices.IsTerminal(device))
            return Problem(StatusCodes.Status409Conflict, TerminalNotDeactivatable);
        if (device.IsActive
            && await db.Devices.Where(d => d.Id == id && d.InstallationId == caller.InstallationId && d.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsActive, false)) > 0)
        {
            V2.V2Audit.Add(db, V2.V2Caller.Get(http), clock.GetUtcNow(), "Device", device.Id, "Deactivated", null, device.Name);
            await db.SaveChangesAsync();
            sync.Nudge(caller.InstallationId, SyncTopic.Devices);
        }
        device.IsActive = false;
        return Results.Ok(ToDto(device));
    }

    // ---------- Xodimlar ----------

    /// <summary>To'liq ro'yxat: upsert; ro'yxatda yo'q xodimlar nofaol qilinadi (telefonda ko'rinmasin).</summary>
    /// <summary>H14: juftlik chegarasi yuqori chegarasi (sutkalik 28 s dan ortig'i bilan).</summary>
    private const int MaxShiftMinutesLimit = 48 * 60;

    private static async Task<IResult> PutEmployees(List<EmployeeDto> items, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync,
        V2.PayrollWorkspace ws, V2.PayrollGate payrollGate)
    {
        var caller = Caller.Get(http);
        if (items.Any(e => e.Id == Guid.Empty || string.IsNullOrWhiteSpace(e.FullName) || e.FullName.Trim().Length > MaxNameLength))
            return Problem(StatusCodes.Status400BadRequest, "Xodim ma'lumoti noto'g'ri.");
        if (items.Select(e => e.Id).Distinct().Count() != items.Count)
            return Problem(StatusCodes.Status400BadRequest, "Takroriy xodim Id.");
        if (items.Any(e => e.MaxShiftMinutes is < 1 or > MaxShiftMinutesLimit))
            return Problem(StatusCodes.Status400BadRequest, "MaxShiftMinutes noto'g'ri.");

        var now = clock.GetUtcNow();
        var existing = await db.Employees.Where(e => e.InstallationId == caller.InstallationId).ToDictionaryAsync(e => e.EmployeeId);
        // Bosqich 5 (reja-zanjir 6.3): agent faqat YANGI tabel yaratadi — mavjud Id yoki band tabel e'tiborsiz (skipped).
        var usedTabels = caller.IsAgent
            ? existing.Values.Where(e => e.TabelNo is not null).Select(e => e.TabelNo!).ToHashSet(StringComparer.Ordinal)
            : null;
        int changed = 0, skipped = 0;
        var applied = new List<(EmployeeDto Dto, string Name, string? Note, string? Tabel)>();
        foreach (var dto in items)
        {
            var name = dto.FullName.Trim();
            var note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim();
            if (note?.Length > MaxNameLength) note = note[..MaxNameLength];
            var tabel = NormalizeTabelNo(dto.TabelNo);

            if (usedTabels is not null && (existing.ContainsKey(dto.Id) || tabel is null || !usedTabels.Add(tabel)))
            {
                skipped++;
                continue;
            }
            if (!existing.Remove(dto.Id, out var snap))
            {
                db.Employees.Add(new EmployeeSnapshot
                {
                    InstallationId = caller.InstallationId,
                    EmployeeId = dto.Id,
                    FullName = name,
                    Note = note,
                    IsActive = dto.IsActive,
                    MaxShiftMinutes = dto.MaxShiftMinutes,
                    TabelNo = tabel,
                    UpdatedAt = now,
                });
                applied.Add((dto, name, note, tabel));
                changed++;
                continue;
            }
            tabel ??= snap.TabelNo; // eski desktop TabelNo yubormaydi — mavjudini o'chirmaymiz
            if (snap.FullName == name && snap.Note == note && snap.IsActive == dto.IsActive && snap.MaxShiftMinutes == dto.MaxShiftMinutes
                && snap.TabelNo == tabel)
                continue;
            snap.FullName = name;
            snap.Note = note;
            snap.IsActive = dto.IsActive;
            snap.MaxShiftMinutes = dto.MaxShiftMinutes;
            snap.TabelNo = tabel;
            snap.UpdatedAt = now;
            applied.Add((dto, name, note, tabel));
            changed++;
        }
        // Bosqich 3: upsert-only. Ro'yxatda yo'q xodim nofaol QILINMAYDI — bir o'rnatmaga bir nechta zavod (desktop) yozadi,
        // har biri faqat o'zi bilganini jo'natadi. Nofaol qilish faqat IsActive=false ni push qilish orqali.
        if (applied.Count == 0)
            await db.SaveChangesAsync();
        else
            await ApplyToStaffAsync(applied, http, caller, ws, payrollGate); // snapshot bilan birga saqlanadi
        if (changed > 0)
            sync.Nudge(caller.InstallationId, SyncTopic.Employees);
        return Results.Ok(new { changed, skipped }); // skipped — agent kaliti uchun e'tiborsiz qolganlar
    }

    /// <summary>
    /// Bosqich 7: v1 yo'li (eski desktop, agent yaratgan xodim) → server oylik xodimlari (Staff): yangi — kartasi (maoshsiz) va faol bo'lsa
    /// ochiq oylarga qator; bor — ism, izoh, faollik, tabel. Snapshot'ni o'zi yozgan — qayta sinxronlanmaydi (MaxShiftMinutes v1 dan).
    /// </summary>
    private static async Task ApplyToStaffAsync(List<(EmployeeDto Dto, string Name, string? Note, string? Tabel)> applied, HttpContext http,
        Caller caller, V2.PayrollWorkspace ws, V2.PayrollGate gate)
    {
        using var lease = await gate.EnterAsync(caller.InstallationId);
        await ws.LoadAsync(caller.InstallationId);
        var machine = caller.ApiKeyId is { } keyId
            ? await ws.Db.ApiKeys.Where(k => k.Id == keyId).Select(k => k.Name).FirstOrDefaultAsync()
            : null;
        var system = new V2.V2Caller(caller.InstallationId, caller.ApiKeyId ?? Guid.Empty, machine ?? "", Guid.Empty,
            caller.IsAgent ? "agent" : "desktop-v1", Contracts.V2.UserRole.Admin, Guid.Empty, http.Connection.RemoteIpAddress?.ToString());
        var engine = ws.NewEngine();
        foreach (var (dto, name, note, tabelText) in applied)
        {
            var tabel = int.TryParse(tabelText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : 0;
            if (ws.Staff.FirstOrDefault(e => e.Id == dto.Id) is not { } employee)
            {
                employee = engine.CreateEmployee(name, 0, null, note);
                employee.Id = dto.Id;
                employee.TabelNo = tabel;
                employee.IsActive = dto.IsActive;
                ws.AddEmployee(employee);
                if (employee.IsActive)
                    foreach (var period in ws.Periods.Where(p => !p.IsClosed))
                        engine.AddLine(period, employee);
                continue;
            }
            engine.RenameEmployee(employee, name);
            if (employee.Note != note)
            {
                engine.Log("Employee", employee.Id, "Note", employee.Note, note);
                employee.Note = note;
            }
            if (tabel > 0 && employee.TabelNo != tabel)
            {
                engine.Log("Employee", employee.Id, "TabelNo", employee.TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture), tabelText);
                employee.TabelNo = tabel;
            }
            engine.SetEmployeeActive(employee, dto.IsActive);
            if (dto.IsActive)
                foreach (var period in ws.Periods.Where(p => !p.IsClosed && p.FindLine(employee.Id) is null))
                    engine.AddLine(period, employee);
        }
        await ws.SaveAsync(engine, system, syncSnapshots: false);
    }

    /// <summary>`updatedSince` — shu vaqtdan (shu jumladan) keyin o'zgarganlar; berilmasa hammasi.</summary>
    private static async Task<IResult> GetEmployees(DateTimeOffset? updatedSince, HttpContext http, ServerDb db)
    {
        var caller = Caller.Get(http);
        var query = db.Employees.AsNoTracking().Where(e => e.InstallationId == caller.InstallationId);
        if (updatedSince is { } since)
        {
            var ticks = since.UtcTicks;
            query = query.Where(e => e.UpdatedAt >= new DateTimeOffset(ticks, TimeSpan.Zero));
        }
        var list = await query.ToListAsync();
        var result = list
            .OrderBy(e => e.FullName, StringComparer.Ordinal)
            .Select(e => new EmployeeDto(e.EmployeeId, e.FullName, e.Note, e.IsActive, e.UpdatedAt, e.MaxShiftMinutes, e.TabelNo))
            .ToList();
        if (caller.IsDevice)
        {
            // B4 (4b-C): telefon A dan ko'chgan — A xodim Id'lari nofaol (telefonda yashirinadi; B xodimlari o'rnida)
            var aliases = db.EmployeeAliases.AsNoTracking().Where(a => a.InstallationId == caller.InstallationId);
            if (updatedSince is { } aliasSince)
            {
                var ticks = aliasSince.UtcTicks;
                aliases = aliases.Where(a => a.CreatedAt >= new DateTimeOffset(ticks, TimeSpan.Zero));
            }
            var rows = await aliases.ToListAsync();
            if (rows.Count > 0)
            {
                var targets = rows.Select(a => a.EmployeeId).Distinct().ToList();
                var names = await db.Employees.AsNoTracking().Where(e => e.InstallationId == caller.InstallationId && targets.Contains(e.EmployeeId))
                    .ToDictionaryAsync(e => e.EmployeeId, e => e.FullName);
                result.AddRange(rows.Select(a => new EmployeeDto(a.AliasId, names.GetValueOrDefault(a.EmployeeId, "—"), null, false, a.CreatedAt)));
            }
        }
        return Results.Ok(result);
    }

    /// <summary>Tabel raqami: bo'sh — null; uzunligi cheklanadi.</summary>
    private static string? NormalizeTabelNo(string? value)
    {
        var t = value?.Trim();
        if (string.IsNullOrEmpty(t))
            return null;
        return t.Length > MaxTabelNoLength ? t[..MaxTabelNoLength] : t;
    }

    // ---------- Davomat ----------

    internal static async Task<long> NextSeqAsync(ServerDb db)
    {
        // batch ichida hali saqlanmagan hisoblagich ham hisobga olinadi
        var counter = db.Counters.Local.FirstOrDefault() ?? await db.Counters.FirstOrDefaultAsync();
        if (counter is null)
        {
            counter = new SeqCounter();
            db.Counters.Add(counter);
        }
        return ++counter.Value;
    }

    /// <summary>
    /// Batch, Id bo'yicha idempotent. Telefon: DeviceId tokendan olinadi. Desktop: DeviceId = null (qo'lda). Agent: voqeadagi
    /// DeviceId (terminal) — Devices'da terminal qatori avtomatik (<see cref="TerminalDevices"/>).
    /// </summary>
    private static async Task<IResult> PostEvents(List<AttendanceEventDto> items, HttpContext http, ServerDb db, TimeProvider clock, WriteGate gate, SyncNotifier sync,
        IOptions<ServerOptions> options)
    {
        var caller = Caller.Get(http);
        if (items.Count > Api.MaxEventsPageSize)
            return Problem(StatusCodes.Status400BadRequest, $"Bir so'rovda ko'pi bilan {Api.MaxEventsPageSize} ta voqea.");
        if (items.Any(e => e.Id == Guid.Empty || e.OccurredAt == default || !Enum.IsDefined(e.Type)))
            return Problem(StatusCodes.Status400BadRequest, "Voqea ma'lumoti noto'g'ri.");

        var employeeIds = items.Select(e => e.EmployeeId).Distinct().ToList();
        var known = await db.Employees
            .Where(e => e.InstallationId == caller.InstallationId && employeeIds.Contains(e.EmployeeId))
            .Select(e => e.EmployeeId)
            .ToListAsync();
        if (known.Count != employeeIds.Count)
        {
            // B4 (4b-C): birlashtirilgan o'rnatmadan ko'chgan telefon A xodim Id'si bilan yuboradi — B xodimiga (voqea Id o'sha)
            var unknownIds = employeeIds.Except(known).ToList();
            var aliases = await db.EmployeeAliases.AsNoTracking()
                .Where(a => a.InstallationId == caller.InstallationId && unknownIds.Contains(a.AliasId))
                .ToDictionaryAsync(a => a.AliasId, a => a.EmployeeId);
            if (aliases.Count != unknownIds.Count)
                return Problem(StatusCodes.Status400BadRequest, "Noma'lum xodim (bu o'rnatmaga tegishli emas).");
            items = items.Select(e => aliases.TryGetValue(e.EmployeeId, out var target) ? e with { EmployeeId = target } : e).ToList();
        }

        PostEventsResponse response;
        var touched = new List<Guid>(); // N3: qayta hisob shu xodimlar bo'yicha
        await gate.Lock.WaitAsync();
        try
        {
            var ids = items.Select(e => e.Id).ToList();
            var existing = (await db.Events.Where(e => ids.Contains(e.Id)).Select(e => e.Id).ToListAsync()).ToHashSet();

            var now = clock.GetUtcNow();
            var (terminals, devicesChanged) = caller.IsAgent
                ? await TerminalDevices.EnsureAsync(db, caller.InstallationId, items.Where(e => !existing.Contains(e.Id)).Select(e => e.DeviceId ?? Guid.Empty), now)
                : ([], false);
            var accepted = new List<Guid>();
            var duplicate = new List<Guid>();
            var added = new List<AttendanceEvent>();
            long lastSeq = 0;
            foreach (var dto in items)
            {
                if (!existing.Add(dto.Id))
                {
                    duplicate.Add(dto.Id);
                    continue;
                }
                lastSeq = await NextSeqAsync(db);
                var row = new AttendanceEvent
                {
                    Seq = lastSeq,
                    Id = dto.Id,
                    InstallationId = caller.InstallationId,
                    EmployeeId = dto.EmployeeId,
                    Type = dto.Type,
                    OccurredAt = dto.OccurredAt,
                    DeviceId = caller.IsAgent
                        ? dto.DeviceId is { } terminal && terminals.Contains(terminal) ? terminal : null
                        : caller.DeviceId,
                    ReceivedAt = now,
                };
                db.Events.Add(row);
                added.Add(row);
                accepted.Add(dto.Id);
            }
            if (caller.IsDevice && added.Count > 0)
                await AuditPhoneAsync(db, caller, http, options.Value, now, added.Select(e => (e, "Added", (string?)null)).ToList());
            await db.SaveChangesAsync();
            if (devicesChanged)
                sync.Nudge(caller.InstallationId, SyncTopic.Devices); // desktop voqeadan oldin qurilma nomini oladi
            if (accepted.Count > 0)
                sync.Nudge(caller.InstallationId, SyncTopic.Events, lastSeq);
            touched.AddRange(added.Select(e => e.EmployeeId));
            response = new PostEventsResponse(accepted, duplicate);
        }
        finally
        {
            gate.Lock.Release();
        }
        if (response.Accepted.Count > 0)
            await V2.PayrollWorkspace.RefreshAfterIngestAsync(http.RequestServices, caller.InstallationId, touched); // B4 (2a), N3
        return Results.Ok(response);
    }

    /// <summary>
    /// Bekor qilish: voqea o'chirilmaydi; yangi Seq oladi — boshqalar kursor orqali ko'radi. Takror chaqirish zararsiz.
    /// B4 (1j): telefon faqat O'ZI yozgan voqeani bekor qiladi — boshqa qurilma/terminal/qo'lda yozilgani 403 (APK 4xx ni doimiy deb
    /// biladi: VoidPending tashlanadi, qayta urinmaydi). Telefon bekor qilishi auditga yoziladi.
    /// </summary>
    private static async Task<IResult> VoidEvent(Guid id, VoidEventRequest req, HttpContext http, ServerDb db, TimeProvider clock, WriteGate gate, SyncNotifier sync,
        IOptions<ServerOptions> options)
    {
        var caller = Caller.Get(http);
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > MaxReasonLength)
            return Problem(StatusCodes.Status400BadRequest, "Sabab majburiy.");

        AttendanceEvent? e;
        var voided = false;
        await gate.Lock.WaitAsync();
        try
        {
            e = await db.Events.FirstOrDefaultAsync(x => x.Id == id && x.InstallationId == caller.InstallationId);
            if (e is null)
                return Problem(StatusCodes.Status404NotFound, "Voqea topilmadi.");
            if (caller.IsDevice && e.DeviceId != caller.DeviceId)
                return Problem(StatusCodes.Status403Forbidden, "Telefon faqat o'zi yozgan voqeani bekor qila oladi.");
            if (!e.IsVoided)
            {
                e.IsVoided = true;
                e.VoidedAt = clock.GetUtcNow();
                e.VoidReason = req.Reason.Trim();
                e.Seq = await NextSeqAsync(db);
                if (caller.IsDevice)
                    await AuditPhoneAsync(db, caller, http, options.Value, e.VoidedAt.Value, [(e, "Voided", e.VoidReason)]);
                await db.SaveChangesAsync();
                sync.Nudge(caller.InstallationId, SyncTopic.Events, e.Seq);
                voided = true;
            }
        }
        finally
        {
            gate.Lock.Release();
        }
        var dto = e.ToDto();
        if (voided)
            await V2.PayrollWorkspace.RefreshAfterIngestAsync(http.RequestServices, caller.InstallationId, [e.EmployeeId]); // B4 (2a), N3
        return Results.Ok(dto);
    }

    /// <summary>
    /// B4 (1j): telefon yozuvi auditga (TZ 5.9) — desktopdagi qo'lda voqea bilan bir xil ko'rinishda (<c>AttendanceEvent</c>,
    /// Added/Voided, «Ism — Keldi dd.MM.yyyy HH:mm»); qayerdan — telefon nomi (Machine) va IP, hisob yo'q (UserLogin «telefon»).
    /// </summary>
    private static async Task AuditPhoneAsync(ServerDb db, Caller caller, HttpContext http, ServerOptions options, DateTimeOffset at,
        IReadOnlyList<(AttendanceEvent Event, string Field, string? Comment)> items)
    {
        var deviceId = caller.DeviceId!.Value;
        var phone = await db.Devices.AsNoTracking().Where(d => d.InstallationId == caller.InstallationId && d.Id == deviceId)
            .Select(d => d.Name).FirstOrDefaultAsync();
        var employeeIds = items.Select(i => i.Event.EmployeeId).Distinct().ToList();
        var names = await db.Employees.AsNoTracking().Where(e => e.InstallationId == caller.InstallationId && employeeIds.Contains(e.EmployeeId))
            .ToDictionaryAsync(e => e.EmployeeId, e => e.FullName);
        var zone = V2.PayrollWorkspace.ResolveZone(options.TimeZone);
        foreach (var (e, field, comment) in items)
        {
            var local = TimeZoneInfo.ConvertTime(e.OccurredAt, zone);
            var text = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{names.GetValueOrDefault(e.EmployeeId)} — {(e.Type == AttendanceType.In ? "Keldi" : "Ketdi")} {local:dd.MM.yyyy HH:mm}").TrimStart(' ', '—');
            db.AuditLog.Add(new AuditRecord
            {
                InstallationId = caller.InstallationId,
                At = at,
                UserLogin = PhoneAuditLogin,
                Machine = phone,
                IpAddress = http.Connection.RemoteIpAddress?.ToString(),
                Entity = Oylik.Core.Domain.AttendanceEngine.EntityName,
                EntityId = e.Id,
                EmployeeId = e.EmployeeId,
                Field = field,
                OldValue = field == "Voided" ? text : null,
                NewValue = field == "Voided" ? null : text,
                Comment = comment,
            });
        }
    }

    /// <summary>Telefon audit yozuvlaridagi «kim» — telefonda hisob yo'q (agent — «agent», eski desktop — «desktop-v1» kabi).</summary>
    public const string PhoneAuditLogin = "telefon";

    private static async Task<IResult> GetEvents(long? sinceSeq, int? limit, HttpContext http, ServerDb db)
    {
        var caller = Caller.Get(http);
        var since = Math.Max(0, sinceSeq ?? 0);
        var take = Math.Clamp(limit ?? Api.MaxEventsPageSize, 1, Api.MaxEventsPageSize);
        var events = await db.Events.AsNoTracking()
            .Where(e => e.InstallationId == caller.InstallationId && e.Seq > since)
            .OrderBy(e => e.Seq)
            .Take(take)
            .ToListAsync();
        var last = events.Count > 0 ? events[^1].Seq : since;
        return Results.Ok(new EventsPageResponse(events.Select(e => e.ToDto()).ToList(), last));
    }
}
