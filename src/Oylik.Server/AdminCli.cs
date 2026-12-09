using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Server.V2;

namespace Oylik.Server;

/// <summary>
/// B4 (1g): server operatori buyruqlari — tiklash faqat shu yerdan (ro'yxat kaliti xodimga berilmaydi). Ishlab turgan konteyner ichida:
/// <c>docker exec &lt;konteyner&gt; dotnet Oylik.Server.dll admin …</c> — o'sha baza, migratsiya qo'llanmaydi, veb-server ishga tushmaydi.
/// Har amal AuditLog'ga yoziladi (Machine = «server-cli»); parol va kod faqat konsolga chiqadi.
/// </summary>
public static class AdminCli
{
    public const string Machine = "server-cli";

    public const int Ok = 0;
    public const int Failed = 1;
    public const int Usage = 2;

    public static bool IsAdminCommand(string[] args) => args.Length > 0 && args[0] == "admin";

    private const string Help = """
        Foydalanish: dotnet Oylik.Server.dll admin <buyruq>
          list                                              o'rnatmalar: Id, nom, xodim/voqea/oy soni, kalitlar
          reset-password --installation <id>                admin paroli (yo'q bo'lsa yaratiladi), admin sessiyalari yopiladi
          join-code --installation <id> --kind desktop|agent  bir martalik ulanish kodi (10 daqiqa)
          revoke-keys --installation <id> [--dry-run]       o'rnatmaning barcha kalitlari (kompyuter, agent), telefonlari va sessiyalari
                                                            bekor (toza o'rnatishda eski o'rnatma uchun; avval --dry-run — faqat sanaydi)
          maintenance [on|off]                              texnik xizmat rejimi (argumentsiz — holat)
          merge-installation --from <A> --to <B> [--events-since yyyy-MM-dd] [--dry-run] [--expect <iz>] [--allow-name-mismatch <tabel,…>]
                                                            ikkinchi o'rnatmani haqiqiysiga qo'shish (avval --dry-run)
          period-diff --installation <id> --year <yyyy> --month <m> --against <eksport.json>   fayl ↔ server oy qatorlari (ismsiz; kod 3 — to'xtash)
        """;

    /// <param name="zone">Mahalliy vaqt zonasi (<c>Oylik:TimeZone</c>) — hisobotdagi kunlar va <c>--events-since</c> uchun; null — +05:00.</param>
    public static async Task<int> RunAsync(string[] args, ServerDb db, TimeProvider clock, TextWriter output, TimeZoneInfo? zone = null)
    {
        var command = args.Length > 1 ? args[1] : "";
        try
        {
            return command switch
            {
                "list" => await ListAsync(db, output),
                "reset-password" => await ResetPasswordAsync(Options(args), db, clock, output),
                "join-code" => await JoinCodeAsync(Options(args), db, clock, output),
                "revoke-keys" => await RevokeKeysAsync(args, db, clock, output),
                "maintenance" => await MaintenanceAsync(args, db, clock, output),
                "merge-installation" => await MergeAsync(args, db, clock, output, zone ?? PayrollWorkspace.ResolveZone(null)),
                "period-diff" => await PeriodDiff.RunAsync(args, db, clock, zone ?? PayrollWorkspace.ResolveZone(null), output),
                _ => Fail(output, Help, Usage),
            };
        }
        catch (UsageException ex)
        {
            return Fail(output, ex.Message + Environment.NewLine + Help, Usage);
        }
    }

    private sealed class UsageException(string message) : Exception(message);

    private static int Fail(TextWriter output, string message, int code)
    {
        output.WriteLine(message);
        return code;
    }

    /// <summary><c>--nom qiymat</c> juftlari (2-argumentdan keyin).</summary>
    private static Dictionary<string, string> Options(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                throw new UsageException($"Noto'g'ri argument: {args[i]}");
            options[args[i][2..]] = args[++i];
        }
        return options;
    }

    private static async Task<Installation> InstallationAsync(Dictionary<string, string> options, ServerDb db)
    {
        if (!options.TryGetValue("installation", out var text) || !Guid.TryParse(text, out var id))
            throw new UsageException("--installation <id> kerak.");
        return await db.Installations.FirstOrDefaultAsync(i => i.Id == id)
               ?? throw new UsageException($"O'rnatma topilmadi: {id}");
    }

    private static async Task<int> ListAsync(ServerDb db, TextWriter output)
    {
        var installations = await db.Installations.AsNoTracking().OrderBy(i => i.CreatedAt).ToListAsync();
        if (installations.Count == 0)
        {
            output.WriteLine("O'rnatma yo'q.");
            return Ok;
        }
        foreach (var i in installations)
        {
            var staff = await db.Staff.CountAsync(e => EF.Property<Guid>(e, ServerDb.InstallationColumn) == i.Id);
            // R1: 0.2.0 dan yangilangan bazada xodimlar hali faqat v1 jadvalida (import-legacy'gacha Staff bo'sh) — «xodim 0» chalg'itadi
            var v1 = await db.Employees.CountAsync(e => e.InstallationId == i.Id);
            var events = await db.Events.CountAsync(e => e.InstallationId == i.Id);
            var periods = await db.Periods.CountAsync(p => EF.Property<Guid>(p, ServerDb.InstallationColumn) == i.Id);
            var users = await db.Users.CountAsync(u => u.InstallationId == i.Id);
            var keys = await db.ApiKeys.AsNoTracking().Where(k => k.InstallationId == i.Id)
                .Select(k => new { k.Kind, Revoked = k.RevokedAt != null, k.LastSeenAt }).ToListAsync();
            var active = keys.Where(k => !k.Revoked).ToList();
            var revoked = keys.Count - active.Count; // B4 (4b-A): bekor qilinganlar faollar qatoriga kirmaydi
            var phones = await ActivePhonesAsync(db, i.Id);
            // K: toza o'rnatish (docs/toza-ornatish.md 1-bo'lim) — eski agent to'xtaganini SQL'siz tasdiqlash: agent kalitlarining (bekor
            // qilinganlari ham) eng so'nggi ko'rinishi, UTC, sekundgacha (kalit daqiqada bir marta yoziladi — ApiKeyAuth.TouchEvery)
            var agentSeen = keys.Where(k => k.Kind == ClientKind.Agent && k.LastSeenAt is not null).Select(k => k.LastSeenAt!.Value)
                .OrderByDescending(t => t.UtcTicks).Select(t => (DateTimeOffset?)t).FirstOrDefault();
            output.WriteLine($"{i.Id}  «{i.Name}»  yaratilgan {i.CreatedAt:yyyy-MM-dd}");
            output.WriteLine($"    xodim {staff} (v1 {v1}) · voqea {events} · oy {periods} · hisob {users} · kalitlar: desktop {active.Count(k => k.Kind == ClientKind.Desktop)}, agent {active.Count(k => k.Kind == ClientKind.Agent)}"
                + (revoked > 0 ? $", bekor qilingan {revoked}" : "")
                + $" · telefon {phones.Count} · agent oxirgi ko'rinish "
                + (agentSeen is { } seen ? seen.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " UTC" : "yo'q"));
        }
        return Ok;
    }

    private static async Task<int> ResetPasswordAsync(Dictionary<string, string> options, ServerDb db, TimeProvider clock, TextWriter output)
    {
        var installation = await InstallationAsync(options, db);
        var now = clock.GetUtcNow();
        var password = PasswordHasher.NewPassword();
        var user = await db.Users.FirstOrDefaultAsync(u => u.InstallationId == installation.Id && u.LoginKey == InstallationSeed.AdminLogin);
        var created = user is null;
        if (user is null)
        {
            user = InstallationSeed.NewAdmin(installation.Id, password, now);
            db.Users.Add(user);
        }
        else
        {
            user.PasswordHash = PasswordHasher.Hash(password);
            user.PasswordChangedAt = now;
            user.Role = UserRole.Admin;
            user.IsActive = true;
            foreach (var s in await db.Sessions.Where(s => s.InstallationId == installation.Id && s.UserId == user.Id && s.RevokedAt == null).ToListAsync())
                s.RevokedAt = now;
        }
        db.AuditLog.Add(new AuditRecord
        {
            InstallationId = installation.Id,
            At = now,
            Machine = Machine,
            Entity = "User",
            EntityId = user.Id,
            Field = created ? "Created" : "Password",
            NewValue = created ? $"{user.Login} ({user.Role})" : null,
            Comment = "server operatori (CLI)",
        });
        await db.SaveChangesAsync();
        await AuthEndpoints.ClearLockoutAsync(db, installation.Id, user.Id); // B4 (1i): qulflangan admin ham darhol kira oladi
        output.WriteLine(created ? "Admin hisobi yaratildi." : "Admin paroli tiklandi, uning sessiyalari yopildi.");
        output.WriteLine($"Login: {user.Login}");
        output.WriteLine($"Parol: {password}");
        output.WriteLine("Parol faqat shu yerda ko'rsatiladi — kirgach almashtiring.");
        return Ok;
    }

    private static async Task<int> JoinCodeAsync(Dictionary<string, string> options, ServerDb db, TimeProvider clock, TextWriter output)
    {
        var installation = await InstallationAsync(options, db);
        var kind = options.GetValueOrDefault("kind") switch
        {
            "desktop" => ClientKind.Desktop,
            "agent" => ClientKind.Agent,
            _ => throw new UsageException("--kind desktop|agent kerak."),
        };
        var now = clock.GetUtcNow();
        string code;
        do code = Secrets.NewPairingCode();
        while (await db.JoinCodes.AnyAsync(c => c.Code == code && c.InstallationId == installation.Id && c.UsedAt == null && c.ExpiresAt > now));
        var expiresAt = now + Api.PairingCodeLifetime;
        var joinCode = new JoinCode { Code = code, InstallationId = installation.Id, ExpiresAt = expiresAt, Kind = kind };
        db.JoinCodes.Add(joinCode);
        db.AuditLog.Add(new AuditRecord
        {
            InstallationId = installation.Id,
            At = now,
            Machine = Machine,
            Entity = "JoinCode",
            EntityId = Guid.Empty,
            Field = "Created",
            NewValue = kind.ToString(),
            Comment = "server operatori (CLI)",
        });
        await db.SaveChangesAsync();
        output.WriteLine($"Kompyuter ID: {installation.Id}");
        output.WriteLine($"Ulanish kodi ({(kind == ClientKind.Agent ? "agent" : "kompyuter")} uchun): {code}");
        output.WriteLine($"Amal qiladi: {expiresAt:yyyy-MM-dd HH:mm} UTC gacha, bir martalik.");
        return Ok;
    }

    /// <summary>
    /// B4 (4b-B): <c>admin maintenance [on|off]</c> — bayroq bazada, ishlab turgan server uni bir necha soniyada o'qiydi (qayta ishga
    /// tushirish shart emas). Holat o'zgarsa — har o'rnatma auditiga.
    /// </summary>
    private static async Task<int> MaintenanceAsync(string[] args, ServerDb db, TimeProvider clock, TextWriter output)
    {
        var action = args.Length > 2 ? args[2] : null;
        if (args.Length > 3 || action is not (null or "on" or "off"))
            throw new UsageException("maintenance [on|off]");
        if (action is not null)
        {
            var changed = await MaintenanceMode.SetAsync(db, action == "on", clock.GetUtcNow(), Machine);
            if (!changed)
                output.WriteLine($"O'zgarmadi — rejim allaqachon {(action == "on" ? "yoqiq" : "o'chiq")}.");
        }
        var since = await MaintenanceMode.ReadAsync(db);
        output.WriteLine(since is { } at
            ? $"Texnik xizmat rejimi: YOQIQ ({at:yyyy-MM-dd HH:mm} UTC dan). Telefon, agent va desktop yozuvlari — 503 (Retry-After {MaintenanceMode.RetryAfterSeconds} s)."
            : "Texnik xizmat rejimi: o'chiq.");
        if (since is not null)
            output.WriteLine("O'tadi: o'qish (GET), " + string.Join(", ", MaintenanceMode.Allowed.Select(a => a.Name)) + ".");
        if (action is not null)
            output.WriteLine("Server o'zgarishni bir necha soniyada o'qiydi (qayta ishga tushirish shart emas).");
        return Ok;
    }

    /// <summary>Faol telefonlar (terminal qatorlari — telefon emas, tokeni yo'q).</summary>
    private static async Task<List<Device>> ActivePhonesAsync(ServerDb db, Guid installationId, bool track = false)
    {
        var query = db.Devices.Where(d => d.InstallationId == installationId && d.IsActive);
        return (await (track ? query : query.AsNoTracking()).ToListAsync()).Where(d => !TerminalDevices.IsTerminal(d)).ToList();
    }

    /// <summary>
    /// K (toza o'rnatish, docs/toza-ornatish.md 1-bo'lim 3-qadam): o'rnatmaning barcha faol kalitlari (kompyuter, agent) —
    /// <see cref="ApiKeyAuth.RevokeAsync"/> (ularning sessiyalari ham), faol telefonlari — nofaol (qurilmani o'chirish bilan bir xil:
    /// token 401, qator qoladi), qolgan ochiq sessiyalar yopiladi, ishlatilmagan ulanish/bog'lash kodlari tugaydi. Har kalit va telefon —
    /// audit (ApiKey·Revoked / Device·Deactivated, izoh «cli»); bitta saqlash. Chiqish — faqat sonlar (ism, kalit yo'q). Boshqa o'rnatmaga
    /// tegmaydi; takror ishga tushirish — hammasi 0. Hub ulanishlari bu jarayondan uzilmaydi (ular yozolmaydi — kalit 401).
    /// </summary>
    private static async Task<int> RevokeKeysAsync(string[] args, ServerDb db, TimeProvider clock, TextWriter output)
    {
        var dryRun = args.Skip(2).Contains("--dry-run");
        var installation = await InstallationAsync(Options([.. args.Where((a, i) => i < 2 || a != "--dry-run")]), db);
        var now = clock.GetUtcNow();
        var keys = await db.ApiKeys.Where(k => k.InstallationId == installation.Id && k.RevokedAt == null).ToListAsync();
        var phones = await ActivePhonesAsync(db, installation.Id, track: !dryRun);
        var sessions = await db.Sessions.Where(s => s.InstallationId == installation.Id && s.RevokedAt == null).ToListAsync();
        var joinCodes = await db.JoinCodes.Where(c => c.InstallationId == installation.Id && c.UsedAt == null && c.ExpiresAt > now).ToListAsync();
        var pairingCodes = await db.PairingCodes.Where(c => c.InstallationId == installation.Id && c.UsedAt == null && c.ExpiresAt > now).ToListAsync();
        var summary = $"kompyuter kaliti {keys.Count(k => k.Kind == ClientKind.Desktop)}, agent kaliti {keys.Count(k => k.Kind == ClientKind.Agent)}, " +
                      $"telefon {phones.Count}, sessiya {sessions.Count}, ochiq kod {joinCodes.Count + pairingCodes.Count}";
        if (dryRun)
        {
            output.WriteLine($"--dry-run: bekor qilinadi — {summary}. Hech narsa o'zgarmadi.");
            return Ok;
        }

        foreach (var key in await ApiKeyAuth.RevokeAsync(db, keys.Select(k => k.Id).ToList(), now))
            db.AuditLog.Add(CliAudit(installation.Id, now, "ApiKey", key.Id, "Revoked", $"{key.Name} ({key.Kind})"));
        foreach (var phone in phones)
        {
            phone.IsActive = false;
            db.AuditLog.Add(CliAudit(installation.Id, now, "Device", phone.Id, "Deactivated", phone.Name));
        }
        foreach (var session in sessions.Where(s => s.RevokedAt is null))
            session.RevokedAt = now;
        foreach (var code in joinCodes)
            code.ExpiresAt = now;
        foreach (var code in pairingCodes)
            code.ExpiresAt = now;
        await db.SaveChangesAsync();
        output.WriteLine($"Bekor qilindi — {summary}.");
        output.WriteLine("Eski agent jarayoni to'xtatilganini alohida tekshiring: kalitsiz ham terminal bilan ishlashda davom etadi.");
        return Ok;
    }

    private static AuditRecord CliAudit(Guid installationId, DateTimeOffset now, string entity, Guid id, string field, string? value) => new()
    {
        InstallationId = installationId,
        At = now,
        Machine = Machine,
        Entity = entity,
        EntityId = id,
        Field = field,
        NewValue = value,
        Comment = "cli",
    };

    /// <summary>B4 (4b-C): <see cref="InstallationMerge"/> — chiqishda xodim ismi yo'q.</summary>
    private static Task<int> MergeAsync(string[] args, ServerDb db, TimeProvider clock, TextWriter output, TimeZoneInfo zone)
    {
        var (options, error) = InstallationMerge.Parse(args);
        if (options is null)
            throw new UsageException(error + Environment.NewLine + InstallationMerge.Usage);
        return InstallationMerge.RunAsync(options, db, clock, zone, output, Machine);
    }
}
