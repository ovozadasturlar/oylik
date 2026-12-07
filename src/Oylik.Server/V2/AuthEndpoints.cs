using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.V2;

/// <summary>docs/api-v2.md §2: kirish, hisoblar, sessiyalar.</summary>
public static class AuthEndpoints
{
    public const string LoginRateLimitPolicy = "login";
    public const int MaxLoginLength = 50;
    public const int MaxPasswordLength = 200;

    /// <summary>
    /// B4 (1i): ketma-ket shuncha noto'g'ri parol → hisob <see cref="FirstLockMinutes"/> daqiqaga qulflanadi (429 ACCOUNT_LOCKED). Qulf
    /// tugagach har yangi xato muddatni ikki barobar qiladi (2, 4, 8 …, ko'pi bilan <see cref="MaxLockMinutes"/>) — muvaffaqiyatli
    /// kirishgacha. Qisqa boshlang'ich qulf: bitta shlyuz IP'si ortidagi begona odam buxgalter/admin'ni uzoq bloklay olmaydi.
    /// </summary>
    public const int MaxFailedLogins = 5;
    public const int FirstLockMinutes = 1;
    public const int MaxLockMinutes = 15;

    /// <summary>
    /// Band qilish shu vaqtdan keyin ham yakunlanmagan bo'lsa (Verify &lt; 1 s; server qayta ishga tushdi, DB xatosi) — eskirgan:
    /// hisoblagich chegarada qotib qolmaydi.
    /// </summary>
    public static readonly TimeSpan StaleReservation = TimeSpan.FromMinutes(2);

    /// <summary>Test uchun sanoq: login'da hisob paroli necha marta tekshirildi (PBKDF2 — faqat band qilishdan o'tgan urinishlar). Faqat o'sadi.</summary>
    internal static int VerifyCalls;

    /// <summary>Xato hisoblagichi o'qish-yozish jarayon ichida ketma-ket (bitta server jarayoni) — parallel urinishlar yo'qolmaydi.</summary>
    private static readonly SemaphoreSlim LockoutGate = new(1, 1);

    public static void Map(WebApplication app)
    {
        app.MapPost(ApiV2.Routes.Login, Login).RequireRateLimiting(LoginRateLimitPolicy).WithAnonymousBodyLimit();
        app.MapPost(ApiV2.Routes.Logout, Logout).RequireUser();
        app.MapPost(ApiV2.Routes.AdminBootstrap, BootstrapAdmin)
            .RequireRegistrationLimits().WithAnonymousBodyLimit();

        app.MapGet(ApiV2.Routes.Users, ListUsers).RequireUser(UserRole.Admin);
        app.MapPost(ApiV2.Routes.Users, CreateUser).RequireUser(UserRole.Admin);
        app.MapMethods(ApiV2.Routes.Users + "/{id:guid}", ["PATCH"], UpdateUser).RequireUser(UserRole.Admin);
        app.MapPost(ApiV2.Routes.Users + "/{id:guid}/password", SetPassword).RequireUser(); // Admin yoki o'zi — ichida

        app.MapGet(ApiV2.Routes.Sessions, ListSessions).RequireUser(UserRole.Admin);
        app.MapDelete(ApiV2.Routes.Sessions + "/{id:guid}", RevokeSession).RequireUser(UserRole.Admin);
    }

    internal static UserDto ToDto(ServerDb db, UserAccount u) => new(u.Id, u.Login, u.Name, u.Role, u.IsActive, u.CreatedAt, db.RowVersionOf(u));

    private static string KeyOf(string login) => login.Trim().ToLowerInvariant();

    private static bool ValidLogin(string? login) =>
        login?.Trim() is { Length: > 0 and <= MaxLoginLength } t && !t.Any(char.IsWhiteSpace) && !t.Any(char.IsControl);

    private static bool ValidPassword(string? password) =>
        password is { Length: >= ApiV2.MinPasswordLength and <= MaxPasswordLength };

    // ---------- Kirish ----------

    /// <summary>
    /// X-Api-Key (Desktop) + login/parol → sessiya. Xato login va xato parol bir xil javob (401) — hisob borligi bildirilmaydi.
    /// B4 (1i): limit IP + login juftligi bo'yicha (<see cref="LoginThrottle"/>; kalit tekshiruvidan oldin); ketma-ket
    /// <see cref="MaxFailedLogins"/> noto'g'ri parol → eksponensial qulf (qulf davomida to'g'ri parol ham 429); eski (kam iteratsiyali)
    /// xesh to'g'ri kirishda qayta xeshlanadi. Parol uzunligi bu yerda tekshirilmaydi — eski qisqa parol ishlaydi.
    /// </summary>
    private static async Task<IResult> Login(LoginRequest req, HttpContext http, ServerDb db, TimeProvider clock, LoginThrottle throttle)
    {
        if (!throttle.TryAcquire(http.Connection.RemoteIpAddress?.ToString(), req.Login, out var retryAfter))
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.StatusCode(StatusCodes.Status429TooManyRequests); // limiter rad javobi kabi (kodsiz)
        }

        var key = http.Request.Headers[Api.ApiKeyHeader].ToString();
        if (key.Length == 0)
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Kalit yo'q.");
        var apiKey = await ApiKeyAuth.FindActiveAsync(db, key); // B4 (4b-A): bekor qilingan kalit bilan kirib bo'lmaydi
        if (apiKey is null)
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Kalit noto'g'ri.");
        if (apiKey.Kind != ClientKind.Desktop)
            return V2Results.Forbidden("Bu kalit turiga ruxsat yo'q.");
        if (!ValidLogin(req.Login) || req.Password is not { Length: > 0 and <= MaxPasswordLength })
            return Invalid();

        var loginKey = KeyOf(req.Login);
        var user = await db.Users.FirstOrDefaultAsync(u => u.InstallationId == apiKey.InstallationId && u.LoginKey == loginKey); // kuzatiladi — RowVersion
        if (user is null)
        {
            PasswordHasher.Verify(req.Password, Dummy); // vaqt bo'yicha farq qilmasin
            return Invalid();
        }
        // B4 (1i): qulf tekshiruvi va urinishni band qilish — Verify'dan OLDIN, atomik (LockoutGate). PBKDF2 — gate'dan tashqarida.
        if (await ReserveAttemptAsync(db, user, clock.GetUtcNow()) is { } blocked)
            return Locked(http, blocked);
        // Faol bo'lmagan hisobga to'g'ri parol ham xato kabi sanaladi — javoblar farqlanmaydi (parol to'g'riligi bilinmaydi)
        if (!VerifyAccountPassword(req.Password, user.PasswordHash) || !user.IsActive)
            return await RecordFailureAsync(db, user, http, clock.GetUtcNow()) is { } left ? Locked(http, left) : Invalid();
        // Verify'dan keyin, sessiyadan OLDIN qayta tekshiruv: parallel xato shu orada qulflagan bo'lsa — 429
        if (await ConfirmSuccessAsync(db, user, clock.GetUtcNow()) is { } lockedLeft)
            return Locked(http, lockedLeft);
        var now = clock.GetUtcNow();
        if (PasswordHasher.NeedsRehash(user.PasswordHash))
            user.PasswordHash = PasswordHasher.Hash(req.Password);

        var token = Secrets.NewToken();
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            InstallationId = apiKey.InstallationId,
            UserId = user.Id,
            TokenHash = Secrets.Hash(token),
            ApiKeyId = apiKey.Id,
            DeviceName = Clip(req.DeviceName?.Trim(), 100) is { Length: > 0 } d ? d : apiKey.Name,
            IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            CreatedAt = now,
            ExpiresAt = now + ApiV2.SessionLifetime,
            LastSeenAt = now,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        return Results.Ok(new LoginResponse(token, session.ExpiresAt, ToDto(db, user)));

        static IResult Invalid() =>
            V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.InvalidCredentials, "Login yoki parol noto'g'ri.");
    }

    /// <summary>
    /// Ro'yxatdan o'tish kaliti + o'rnatma → <c>admin</c> hisobi — FAQAT o'rnatmada birorta hisob yo'q bo'lsa (B1 dan oldingi
    /// o'rnatmalar). B4 (1g): hisob bor bo'lsa 403 — parol tiklash faqat server operatoridan (<c>admin reset-password</c>, AdminCli):
    /// ro'yxat kaliti (yoki uni bir marta tergan xodim) mavjud admin'ni egallay olmaydi.
    /// </summary>
    private static async Task<IResult> BootstrapAdmin(BootstrapAdminRequest req, HttpContext http, ServerDb db, TimeProvider clock,
        Microsoft.Extensions.Options.IOptions<ServerOptions> options, SyncNotifier sync, ILoggerFactory logs)
    {
        var expected = options.Value.EffectiveRegistrationKey;
        if (expected is null || !Secrets.FixedTimeEquals(req.RegistrationKey ?? "", expected))
            return V2Results.Problem(StatusCodes.Status403Forbidden, ProblemCodes.InvalidCredentials, "Ro'yxatdan o'tish kaliti noto'g'ri.");
        if (!await db.Installations.AnyAsync(i => i.Id == req.InstallationId))
            return V2Results.NotFound("O'rnatma topilmadi.");

        if (await db.Users.AnyAsync(u => u.InstallationId == req.InstallationId))
        {
            logs.CreateLogger("Oylik.Auth").LogWarning("Admin bootstrap rad etildi (hisoblar bor): o'rnatma {InstallationId}, IP {Ip}",
                req.InstallationId, http.Connection.RemoteIpAddress);
            return V2Results.Forbidden("O'rnatmada hisoblar bor — parolni server operatori tiklaydi (admin reset-password).");
        }

        var now = clock.GetUtcNow();
        var password = PasswordHasher.NewPassword();
        var user = InstallationSeed.NewAdmin(req.InstallationId, password, now);
        const bool created = true;
        db.Users.Add(user);
        db.AuditLog.Add(new AuditRecord
        {
            InstallationId = req.InstallationId,
            At = now,
            IpAddress = http.Connection.RemoteIpAddress?.ToString(),
            Entity = "User",
            EntityId = user.Id,
            Field = created ? "Created" : "Password",
            NewValue = created ? $"{user.Login} ({user.Role})" : null,
            Comment = "bootstrap (ro'yxat kaliti)",
        });
        await db.SaveChangesAsync();
        logs.CreateLogger("Oylik.Auth").LogWarning("Admin bootstrap: o'rnatma {InstallationId}, {Action}", req.InstallationId, created ? "yaratildi" : "parol tiklandi");
        sync.Nudge(req.InstallationId, SyncTopic.Users);
        return Results.Ok(new BootstrapAdminResponse(user.Login, password, created));
    }

    private static readonly string Dummy = PasswordHasher.Hash(Guid.NewGuid().ToString());

    /// <summary>429 ACCOUNT_LOCKED; Detail — necha daqiqa qoldi (butun son, yuqoriga yaxlitlangan), Retry-After — soniya.</summary>
    private static IResult Locked(HttpContext http, TimeSpan left)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
        http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(left.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return V2Results.Problem(StatusCodes.Status429TooManyRequests, ProblemCodes.AccountLocked,
            $"Hisob vaqtincha qulflangan — {minutes} daqiqadan keyin qayta urinib ko'ring.",
            minutes.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// B4 (1i): urinishni band qilish (Verify'dan oldin, <see cref="LockoutGate"/> ichida, bazadan yangi o'qib). Qulf bo'lsa — qolgan vaqt.
    /// Band qilingan urinish xato hisoblagichiga qo'shiladi (muvaffaqiyatda <see cref="ConfirmSuccessAsync"/> o'chiradi): parallel
    /// urinishlar ham shu hisobda — chegaradan ortig'i Verify'ga yetmaydi (birinchi bosqichda <see cref="MaxFailedLogins"/>, qulfdan keyin 1).
    /// Har band qilish vaqti <see cref="LoginLockout.LastFailureAt"/> ga yoziladi; chegarada, lekin oxirgisi <see cref="StaleReservation"/>
    /// dan eski bo'lsa — yakunlanmagan deb hisoblanadi: bitta haqiqiy urinish qoladi (xato bo'lsa — qulf).
    /// </summary>
    private static async Task<TimeSpan?> ReserveAttemptAsync(ServerDb db, UserAccount user, DateTimeOffset now)
    {
        await LockoutGate.WaitAsync();
        try
        {
            var row = await LoadLockoutAsync(db, user);
            if (row?.LockedUntil is { } until && until > now)
                return until - now;
            var isNew = row is null;
            row ??= new LoginLockout { InstallationId = user.InstallationId, UserId = user.Id, LastFailureAt = now };
            var limit = row.LockMinutes > 0 ? 1 : MaxFailedLogins;
            if (row.Failures >= limit)
            {
                if (now - row.LastFailureAt < StaleReservation)
                    return TimeSpan.FromMinutes(NextLockMinutes(row)); // band qilinganlar tekshirilmoqda — natijasi qulf bo'lishi kutiladi
                row.Failures = limit - 1; // yakunlanmagan band qilishlar eskirgan — bitta haqiqiy urinish qoladi
            }
            row.Failures++;
            row.LastFailureAt = now;
            await SaveLockoutAsync(db, row, isNew);
            return null;
        }
        finally
        {
            LockoutGate.Release();
        }
    }

    private static bool VerifyAccountPassword(string? password, string hash)
    {
        Interlocked.Increment(ref VerifyCalls);
        return PasswordHasher.Verify(password, hash);
    }

    /// <summary>Qulf tugagan, kirilmagan — yangi xato ikki barobar; birinchi bosqich — <see cref="FirstLockMinutes"/>.</summary>
    private static int NextLockMinutes(LoginLockout row) => row.LockMinutes > 0 ? Math.Min(row.LockMinutes * 2, MaxLockMinutes) : FirstLockMinutes;

    /// <summary>
    /// Noto'g'ri parol (band qilingan urinish xato bo'lib chiqdi): chegaraga yetsa — qulf (audit bilan). Qaytaradi: qulfning qolgan vaqti.
    /// Band qilish o'chirilgan bo'lsa (parallel muvaffaqiyatli kirish) — xato yangidan sanaladi.
    /// </summary>
    private static async Task<TimeSpan?> RecordFailureAsync(ServerDb db, UserAccount user, HttpContext http, DateTimeOffset now)
    {
        await LockoutGate.WaitAsync();
        try
        {
            var row = await LoadLockoutAsync(db, user);
            if (row?.LockedUntil is { } until && until > now)
                return until - now; // parallel urinish qulfni allaqachon qo'ygan
            var isNew = row is null;
            row ??= new LoginLockout { InstallationId = user.InstallationId, UserId = user.Id, Failures = 1 };
            row.LastFailureAt = now;
            int? minutes = row.LockMinutes > 0 || row.Failures >= MaxFailedLogins ? NextLockMinutes(row) : null;
            if (minutes is { } m)
            {
                row.LockedUntil = now + TimeSpan.FromMinutes(m);
                row.LockMinutes = m;
                row.Failures = 0;
                db.AuditLog.Add(new AuditRecord
                {
                    InstallationId = user.InstallationId,
                    At = now,
                    IpAddress = http.Connection.RemoteIpAddress?.ToString(),
                    Entity = "User",
                    EntityId = user.Id,
                    Field = "Locked",
                    NewValue = $"{user.Login} — {m} daqiqa",
                    Comment = m == FirstLockMinutes ? $"ketma-ket {MaxFailedLogins} ta noto'g'ri parol" : "qulfdan keyin yana noto'g'ri parol",
                });
            }
            await SaveLockoutAsync(db, row, isNew);
            return minutes is { } locked ? TimeSpan.FromMinutes(locked) : null;
        }
        finally
        {
            LockoutGate.Release();
        }
    }

    /// <summary>
    /// To'g'ri parol (Verify'dan keyin, sessiyadan OLDIN): shu orada parallel xato qulflagan bo'lsa — qolgan vaqt (429); aks holda
    /// hisoblagich, band qilishlar va daraja o'chadi.
    /// </summary>
    private static async Task<TimeSpan?> ConfirmSuccessAsync(ServerDb db, UserAccount user, DateTimeOffset now)
    {
        await LockoutGate.WaitAsync();
        try
        {
            var row = await LoadLockoutAsync(db, user);
            if (row?.LockedUntil is { } until && until > now)
                return until - now;
            if (row is not null)
                await ClearLockoutAsync(db, user.InstallationId, user.Id);
            return null;
        }
        finally
        {
            LockoutGate.Release();
        }
    }

    /// <summary>Har bosqichda bazadan yangi o'qiladi (kuzatilmaydi) — boshqa so'rovlar yozgani ko'rinadi.</summary>
    private static Task<LoginLockout?> LoadLockoutAsync(ServerDb db, UserAccount user) =>
        db.LoginLockouts.AsNoTracking().FirstOrDefaultAsync(x => x.InstallationId == user.InstallationId && x.UserId == user.Id);

    private static async Task SaveLockoutAsync(ServerDb db, LoginLockout row, bool isNew)
    {
        if (isNew)
            db.LoginLockouts.Add(row);
        else
            db.LoginLockouts.Update(row);
        await db.SaveChangesAsync();
        db.Entry(row).State = EntityState.Detached;
    }

    /// <summary>To'g'ri kirish (qulfdan tashqari), parol almashishi, operator tiklashi — qulf, hisoblagich va daraja o'chadi.</summary>
    internal static Task ClearLockoutAsync(ServerDb db, Guid installationId, Guid userId) =>
        db.LoginLockouts.Where(x => x.InstallationId == installationId && x.UserId == userId).ExecuteDeleteAsync();

    private static string? Clip(string? value, int max) => value is { Length: > 0 } v && v.Length > max ? v[..max] : value;

    private static async Task<IResult> Logout(HttpContext http, ServerDb db, TimeProvider clock)
    {
        var caller = V2Caller.Get(http);
        var session = await db.Sessions.FirstAsync(s => s.Id == caller.SessionId);
        session.RevokedAt = clock.GetUtcNow();
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    // ---------- Hisoblar (Admin) ----------

    private static async Task<IResult> ListUsers(HttpContext http, ServerDb db)
    {
        var caller = V2Caller.Get(http);
        var users = await db.Users.Where(u => u.InstallationId == caller.InstallationId).OrderBy(u => u.LoginKey).ToListAsync();
        return Results.Ok(users.Select(u => ToDto(db, u)).ToList());
    }

    private static async Task<IResult> CreateUser(CreateUserRequest req, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        if (!ValidLogin(req.Login))
            return V2Results.Validation("Login noto'g'ri (1–50 belgi, bo'shliqsiz).");
        if (req.Name?.Trim() is not { Length: > 0 and <= 100 } name)
            return V2Results.Validation("Ism noto'g'ri.");
        if (!Enum.IsDefined(req.Role))
            return V2Results.Validation("Rol noto'g'ri.");
        if (!ValidPassword(req.Password))
            return V2Results.Validation($"Parol kamida {ApiV2.MinPasswordLength} belgi.");
        var loginKey = KeyOf(req.Login);
        if (await db.Users.AnyAsync(u => u.InstallationId == caller.InstallationId && u.LoginKey == loginKey))
            return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, "Bu login band.");

        var now = clock.GetUtcNow();
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            InstallationId = caller.InstallationId,
            Login = req.Login.Trim(),
            LoginKey = loginKey,
            Name = name,
            Role = req.Role,
            PasswordHash = PasswordHasher.Hash(req.Password),
            CreatedAt = now,
        };
        db.Users.Add(user);
        V2Audit.Add(db, caller, now, "User", user.Id, "Created", null, $"{user.Login} ({user.Role})");
        await db.SaveChangesAsync();
        sync.Nudge(caller.InstallationId, SyncTopic.Users);
        return Results.Ok(ToDto(db, user));
    }

    private static async Task<IResult> UpdateUser(Guid id, UpdateUserRequest req, HttpContext http, ServerDb db, TimeProvider clock, SyncNotifier sync)
    {
        var caller = V2Caller.Get(http);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.InstallationId == caller.InstallationId);
        if (user is null)
            return V2Results.NotFound();
        if (!db.ExpectRowVersion(user, req.RowVersion))
            return V2Results.Validation("rowVersion kerak.");
        if (req.Name is not null && req.Name.Trim() is not { Length: > 0 and <= 100 })
            return V2Results.Validation("Ism noto'g'ri.");
        if (req.Role is { } role && !Enum.IsDefined(role))
            return V2Results.Validation("Rol noto'g'ri.");

        var now = clock.GetUtcNow();
        var losesAdmin = user is { Role: UserRole.Admin, IsActive: true }
                         && (req.Role is { } r && r != UserRole.Admin || req.IsActive == false);
        if (losesAdmin && !await db.Users.AnyAsync(u => u.InstallationId == caller.InstallationId && u.Id != id && u.IsActive && u.Role == UserRole.Admin))
            return V2Results.Problem(StatusCodes.Status409Conflict, ProblemCodes.Validation, "Oxirgi faol Admin hisobini o'zgartirib bo'lmaydi.");

        if (req.Name?.Trim() is { } newName && newName != user.Name)
        {
            V2Audit.Add(db, caller, now, "User", user.Id, "Name", user.Name, newName);
            user.Name = newName;
        }
        if (req.Role is { } newRole && newRole != user.Role)
        {
            V2Audit.Add(db, caller, now, "User", user.Id, "Role", user.Role.ToString(), newRole.ToString());
            user.Role = newRole;
        }
        if (req.IsActive is { } active && active != user.IsActive)
        {
            V2Audit.Add(db, caller, now, "User", user.Id, "IsActive", user.IsActive.ToString(), active.ToString());
            user.IsActive = active;
            if (!active)
                await RevokeSessionsAsync(db, caller.InstallationId, user.Id, now, except: null);
        }

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return await CurrentUserConflictAsync(db, caller.InstallationId, id);
        }
        sync.Nudge(caller.InstallationId, SyncTopic.Users);
        return Results.Ok(ToDto(db, user));
    }

    /// <summary>
    /// Admin — boshqa hisob (joriy parolsiz); o'z paroli — joriy parol bilan (B4 1i: Admin ham — ochiq qolgan sessiyadan parolni
    /// egallab bo'lmasin). Boshqa sessiyalari yopiladi, hisob qulfi o'chadi.
    /// </summary>
    private static async Task<IResult> SetPassword(Guid id, SetPasswordRequest req, HttpContext http, ServerDb db, TimeProvider clock)
    {
        var caller = V2Caller.Get(http);
        var self = caller.UserId == id;
        if (!self && caller.Role != UserRole.Admin)
            return V2Results.Forbidden();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.InstallationId == caller.InstallationId);
        if (user is null)
            return V2Results.NotFound();
        if (self && !PasswordHasher.Verify(req.CurrentPassword, user.PasswordHash))
            return V2Results.Problem(StatusCodes.Status403Forbidden, ProblemCodes.InvalidCredentials, "Joriy parol noto'g'ri.");
        if (!ValidPassword(req.NewPassword))
            return V2Results.Validation($"Parol kamida {ApiV2.MinPasswordLength} belgi.");

        var now = clock.GetUtcNow();
        user.PasswordHash = PasswordHasher.Hash(req.NewPassword);
        user.PasswordChangedAt = now;
        await RevokeSessionsAsync(db, caller.InstallationId, user.Id, now, except: self ? caller.SessionId : null);
        V2Audit.Add(db, caller, now, "User", user.Id, "Password", null, null, self ? "o'zi" : $"admin: {caller.Login}");
        await db.SaveChangesAsync();
        await ClearLockoutAsync(db, caller.InstallationId, user.Id);
        return Results.NoContent();
    }

    private static async Task RevokeSessionsAsync(ServerDb db, Guid installationId, Guid userId, DateTimeOffset now, Guid? except)
    {
        var sessions = await db.Sessions
            .Where(s => s.InstallationId == installationId && s.UserId == userId && s.RevokedAt == null && s.Id != except)
            .ToListAsync();
        foreach (var s in sessions)
            s.RevokedAt = now;
    }

    private static async Task<IResult> CurrentUserConflictAsync(ServerDb db, Guid installationId, Guid id)
    {
        db.ChangeTracker.Clear();
        var current = await db.Users.FirstAsync(u => u.Id == id && u.InstallationId == installationId);
        return V2Results.Conflict(ToDto(db, current));
    }

    // ---------- Sessiyalar (Admin) ----------

    private static async Task<IResult> ListSessions(HttpContext http, ServerDb db, TimeProvider clock)
    {
        var caller = V2Caller.Get(http);
        var now = clock.GetUtcNow();
        var sessions = await db.Sessions.AsNoTracking()
            .Where(s => s.InstallationId == caller.InstallationId && s.RevokedAt == null)
            .ToListAsync();
        var logins = await db.Users.AsNoTracking().Where(u => u.InstallationId == caller.InstallationId)
            .ToDictionaryAsync(u => u.Id, u => u.Login);
        return Results.Ok(sessions.Where(s => s.ExpiresAt > now)
            .OrderByDescending(s => s.LastSeenAt ?? s.CreatedAt)
            .Select(s => new SessionDto(s.Id, s.UserId, logins.GetValueOrDefault(s.UserId, "?"), s.DeviceName, s.CreatedAt, s.ExpiresAt, s.LastSeenAt))
            .ToList());
    }

    private static async Task<IResult> RevokeSession(Guid id, HttpContext http, ServerDb db, TimeProvider clock)
    {
        var caller = V2Caller.Get(http);
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == id && s.InstallationId == caller.InstallationId);
        if (session is null)
            return V2Results.NotFound();
        if (session.RevokedAt is null)
        {
            var now = clock.GetUtcNow();
            session.RevokedAt = now;
            V2Audit.Add(db, caller, now, "Session", session.Id, "Revoked", null, session.DeviceName);
            await db.SaveChangesAsync();
        }
        return Results.NoContent();
    }
}
