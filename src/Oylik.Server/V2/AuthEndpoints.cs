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

    public static void Map(WebApplication app)
    {
        app.MapPost(ApiV2.Routes.Login, Login).RequireRateLimiting(LoginRateLimitPolicy);
        app.MapPost(ApiV2.Routes.Logout, Logout).RequireUser();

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
    /// </summary>
    private static async Task<IResult> Login(LoginRequest req, HttpContext http, ServerDb db, TimeProvider clock)
    {
        var key = http.Request.Headers[Api.ApiKeyHeader].ToString();
        if (key.Length == 0)
            return V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.SessionExpired, "Kalit yo'q.");
        var keyHash = Secrets.Hash(key);
        var apiKey = await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.KeyHash == keyHash);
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
        if (!PasswordHasher.Verify(req.Password, user.PasswordHash) || !user.IsActive)
            return Invalid();

        var now = clock.GetUtcNow();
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
            V2Results.Problem(StatusCodes.Status401Unauthorized, ProblemCodes.NoPermission, "Login yoki parol noto'g'ri.");
    }

    private static readonly string Dummy = PasswordHasher.Hash(Guid.NewGuid().ToString());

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

    /// <summary>Admin — istalgan hisob (joriy parolsiz); o'zi — joriy parol bilan. Boshqa sessiyalari yopiladi.</summary>
    private static async Task<IResult> SetPassword(Guid id, SetPasswordRequest req, HttpContext http, ServerDb db, TimeProvider clock)
    {
        var caller = V2Caller.Get(http);
        var self = caller.UserId == id;
        if (!self && caller.Role != UserRole.Admin)
            return V2Results.Forbidden();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.InstallationId == caller.InstallationId);
        if (user is null)
            return V2Results.NotFound();
        if (self && caller.Role != UserRole.Admin && !PasswordHasher.Verify(req.CurrentPassword, user.PasswordHash))
            return V2Results.Problem(StatusCodes.Status403Forbidden, ProblemCodes.NoPermission, "Joriy parol noto'g'ri.");
        if (!ValidPassword(req.NewPassword))
            return V2Results.Validation($"Parol kamida {ApiV2.MinPasswordLength} belgi.");

        var now = clock.GetUtcNow();
        user.PasswordHash = PasswordHasher.Hash(req.NewPassword);
        user.PasswordChangedAt = now;
        await RevokeSessionsAsync(db, caller.InstallationId, user.Id, now, except: self ? caller.SessionId : null);
        V2Audit.Add(db, caller, now, "User", user.Id, "Password", null, null, self ? "o'zi" : $"admin: {caller.Login}");
        await db.SaveChangesAsync();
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
