using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Oylik.Contracts;

namespace Oylik.Server;

// TZ 6 "Ma'lumotlar". Kalit/token faqat SHA-256 hash ko'rinishida saqlanadi.

public sealed class Installation
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Bosqich 3: muvaffaqiyatli join'lar sanagichi — MONOTON (kamaymaydi, kalit o'chirilsa ham qayta ishlatilmaydi).
    /// Har ulangan mashina sayt raqami = shu qiymat; tabel diapazoni <see cref="ApiKey.TabelBaseOf"/>.
    /// </summary>
    public int JoinCount { get; set; }
}

/// <summary>
/// Bosqich 3: desktop kaliti (X-Api-Key). O'rnatmaga 1:ko'p — asosiy mashina (ro'yxatdan o'tganda, sayt 0) va har join
/// qilgan mashina o'z kalitini oladi (bitta kalit ulashilmaydi).
/// </summary>
public sealed class ApiKey
{
    public Guid Id { get; set; }
    public Guid InstallationId { get; set; }
    public string KeyHash { get; set; } = "";

    /// <summary>Mashina nomi (join so'rovidagi; asosiy — o'rnatma nomi).</summary>
    public string Name { get; set; } = "";

    /// <summary>0 — asosiy mashina; 1, 2, ... — join tartibi.</summary>
    public int SiteIndex { get; set; }

    /// <summary>Bosqich 5: kalit kimniki — desktop (to'liq) yoki agent (terminal ko'prigi, cheklangan). Eski kalitlar — Desktop.</summary>
    public ClientKind Kind { get; set; } = ClientKind.Desktop;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// B4 (4b-A): bekor qilingan payt — qaytarib bo'lmaydi. Bekor qilingan kalit hamma joyda 401 (kalit noto'g'ri kabi), uning sessiyalari
    /// yopiladi, hub ulanishi uziladi; agent kaliti terminal egasi hisoblanmaydi (yangi agent oladi). Qator o'chirilmaydi (audit, nom).
    /// </summary>
    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>Oxirgi muvaffaqiyatli so'rov (daqiqada bir marta yoziladi — <see cref="ApiKeyAuth.TouchEvery"/>).</summary>
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>
    /// 0.3.4: kompyuterning xeshlangan identifikatori (JOIN so'rovidan, <c>MachineIdentity</c>; faqat [0-9a-f], ≤ <see cref="MachineIdMaxLength"/>).
    /// Shu o'rnatmada shu turdagi shu kompyuterdan qayta JOIN — eski kalit bekor qilinadi. null — eski klient yoki asosiy (ro'yxatdan o'tish) kaliti.
    /// </summary>
    public string? MachineId { get; set; }

    public const int MachineIdMaxLength = 64;

    /// <summary>Sayt tabel diapazoni boshi: 0 → 1 (asosiy, lokal default), n → n·1 000 000 + 1.</summary>
    public static int TabelBaseOf(int siteIndex) => siteIndex * 1_000_000 + 1;
}

/// <summary>Bosqich 3: ikkinchi mashina uchun ulanish kodi — telefon <see cref="PairingCode"/> dan ALOHIDA jadval.</summary>
public sealed class JoinCode
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public Guid InstallationId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }

    /// <summary>B4 (1c): qanday kalit beriladi — kodni YARATUVCHI belgilaydi; JOIN'dagi tur farq qilsa 400.</summary>
    public ClientKind Kind { get; set; } = ClientKind.Desktop;
}

public sealed class Device
{
    public Guid Id { get; set; }
    public Guid InstallationId { get; set; }
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public DateTimeOffset PairedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// 0.3.5: telefonning xeshlangan apparat identifikatori (bog'lash so'rovidan; faqat [0-9a-f], ≤ <see cref="HardwareIdMaxLength"/>).
    /// Shu o'rnatmada shu identifikator bilan qayta bog'lansa eski faol qurilma uziladi. Terminal qatori va eski telefonlar — null.
    /// </summary>
    public string? HardwareId { get; set; }

    public const int HardwareIdMaxLength = 64;
}

public sealed class PairingCode
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public Guid InstallationId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

public sealed class EmployeeSnapshot
{
    public Guid InstallationId { get; set; }
    public Guid EmployeeId { get; set; }
    public string FullName { get; set; } = "";
    public string? Note { get; set; }
    public bool IsActive { get; set; }

    /// <summary>H14: juftlik chegarasi (daqiqa) — telefon «Ichkarida» uchun; null — Api.DefaultMaxShift.</summary>
    public int? MaxShiftMinutes { get; set; }

    /// <summary>Bosqich 3: doimiy tabel raqami — ko'p-zavodda har zavod terminali xodimni shu raqam bilan taniydi. null — berilmagan.</summary>
    public string? TabelNo { get; set; }

    /// <summary>Server vaqti — o'zgarish serverga yetgan payt (telefon `updatedSince` kursori uchun).</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AttendanceEvent
{
    /// <summary>
    /// Sinxronizatsiya kursori: voqea qo'shilganda va bekor qilinganda yangi (o'suvchi) qiymat oladi —
    /// shunda `sinceSeq` bilan tortgan desktop bekor qilishni ham ko'radi.
    /// </summary>
    public long Seq { get; set; }
    public Guid Id { get; set; }
    public Guid InstallationId { get; set; }
    public Guid EmployeeId { get; set; }
    public AttendanceType Type { get; set; }

    /// <summary>
    /// Voqea vaqti (telefon/terminal/desktop), offset bilan — DTO'da shunday qaytadi. Bazada ikki ustun:
    /// <see cref="OccurredAtUtc"/> (PostgreSQL <c>timestamptz</c>, UTC — saralash/filtr to'g'ri) va <see cref="OccurredOffsetMinutes"/>.
    /// </summary>
    public DateTimeOffset OccurredAt
    {
        get => OccurredAtUtc.ToOffset(TimeSpan.FromMinutes(OccurredOffsetMinutes));
        set
        {
            OccurredAtUtc = value.ToUniversalTime();
            OccurredOffsetMinutes = (short)value.Offset.TotalMinutes;
        }
    }

    /// <summary>Ustun <c>"OccurredAt"</c>: PostgreSQL'da <c>timestamptz</c> (UTC). 2026-12 gacha matn edi (ikki format).</summary>
    public DateTimeOffset OccurredAtUtc { get; set; }

    /// <summary>Asl offset, daqiqa (+05:00 → 300) — <see cref="OccurredAt"/> ni aynan qaytarish uchun.</summary>
    public short OccurredOffsetMinutes { get; set; }
    public Guid? DeviceId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public bool IsVoided { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    public string? VoidReason { get; set; }

    /// <summary>Bosqich 7 (A11): qo'lda (v2 desktop) qo'shilgan voqea izohi; terminal/telefon voqeasida null.</summary>
    public string? Note { get; set; }

    public ServerEventDto ToDto() => new(Seq, Id, EmployeeId, Type, OccurredAt, DeviceId, ReceivedAt, IsVoided, VoidedAt, VoidReason);
}

/// <summary>Bosqich 5: desktop bergan, agent terminalda bajaradigan buyruq.</summary>
public sealed class TerminalCommand
{
    public Guid Id { get; set; }
    public Guid InstallationId { get; set; }
    public TerminalCommandType Type { get; set; }
    public Guid? EmployeeId { get; set; }

    /// <summary>UploadFace — JPEG; SetMode — UTF-8 "true"/"false". Faqat agentga qaytariladi.</summary>
    public byte[]? Payload { get; set; }
    public TerminalCommandStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }

    /// <summary>CaptureFace natijasi (JPEG) — desktopga qaytariladi.</summary>
    public byte[]? Result { get; set; }

    /// <summary>Holat o'zgargan oxirgi payt (desktop <c>since</c> kursori).</summary>
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Ko'p-zavod: qaysi agent uchun (ApiKey Id); null — istalgan.</summary>
    public Guid? TargetAgentId { get; set; }

    /// <summary>Buyruqni olgan agent (Running qilgan) — natijani faqat u yozadi.</summary>
    public Guid? TakenByAgentId { get; set; }
}

/// <summary>Bosqich 5: agent yozgan terminal holati (har agentga bitta) — <see cref="TerminalStatusDto"/> JSON ko'rinishida.</summary>
public sealed class TerminalStatusRecord
{
    public Guid InstallationId { get; set; }

    /// <summary>Agent = uning ApiKey Id'si (ko'p-zavod: har agent o'z qatori).</summary>
    public Guid AgentId { get; set; }
    public string Json { get; set; } = "";
    public DateTimeOffset ReportedAt { get; set; }
}

/// <summary>Bosqich 5: xodim yuz rasmi (JPEG) — terminal almashsa PushAll qayta yozadi.</summary>
public sealed class EmployeeFace
{
    public Guid InstallationId { get; set; }
    public Guid EmployeeId { get; set; }
    public byte[] Jpeg { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Bosqich 8 (docs/reja-agent-kopterminal.md §1): terminal sozlamasi nusxasi — yozuvchi FAQAT agent (egasi). Kalit (o'rnatma, seriya).
/// <see cref="DeviceId"/> — agent holat xabarida beradi (server formulani bilmaydi); Devices qatori nomi <see cref="Name"/> dan.
/// </summary>
public sealed class Terminal
{
    public Guid InstallationId { get; set; }
    public string Serial { get; set; } = "";
    public string Name { get; set; } = "";
    public Oylik.Contracts.V2.TerminalMode Mode { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Egasi — agent ApiKey Id'si. Boshqa agent shu seriyani yoza olmaydi (TERMINAL_OWNED), kaliti o'chirilsa — oladi.</summary>
    public Guid? OwnerAgentId { get; set; }
    public string? Model { get; set; }
    public string? Firmware { get; set; }
    public string? LastIp { get; set; }
    public Guid? DeviceId { get; set; }

    // Holat (POST terminals/status)
    public bool? Online { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public string? LastError { get; set; }
    public int? UsersCount { get; set; }
    public int? FacesCount { get; set; }
    public int? ClockDriftSec { get; set; }
    public DateTimeOffset? StatusAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public enum TapResult
{
    Accepted = 0,
    /// <summary>A10: 2 daqiqa ichida shu turdagi voqea bor (manbalar orasida) — voqea yozilmadi.</summary>
    Skipped = 1,
    /// <summary>O'tish davri: eski agent shu tanishni v1 voqea sifatida yozgan.</summary>
    Legacy = 2,
}

/// <summary>Bosqich 8: xom tanish (agent → server) — idempotentlik kaliti (o'rnatma, seriya, SerialNo, vaqt).</summary>
public sealed class TerminalTap
{
    public Guid InstallationId { get; set; }
    public string TerminalSerial { get; set; } = "";
    public long SerialNo { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string EmployeeNo { get; set; } = "";
    public string? ButtonStatus { get; set; }
    public TapResult Result { get; set; }

    /// <summary>Yozilgan (yoki takror deb topilgan) voqea; Skipped — A10 bo'yicha mos kelgan voqea.</summary>
    public Guid? EventId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>
/// B4 (4b-C): birlashtirilgan o'rnatmadagi (A) xodim Id'si → shu o'rnatma (B) xodimi. Telefon A dan ko'chgach ham navbatdagi va keyingi
/// voqealarni A xodim Id'lari bilan yuboradi — v1 POST events ularni B xodimiga almashtiradi (voqea Id o'sha); v1 GET employees telefonga
/// alias Id'larni nofaol qilib beradi (telefonda A xodimlari yashirinadi). Faqat <c>admin merge-installation</c> yozadi.
/// </summary>
public sealed class EmployeeAlias
{
    public Guid InstallationId { get; set; }
    public Guid AliasId { get; set; }
    public Guid EmployeeId { get; set; }
    public Guid SourceInstallationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// B4 (1i): hisob qulfi — ketma-ket noto'g'ri parollar, eksponensial (1 → 2 → 4 → 8 → 15 daqiqa). <see cref="UserAccount"/> dan alohida: PostgreSQL'da hisob qatorining versiyasi
/// (<c>xmin</c>) har yozuvda o'zgaradi — noto'g'ri urinish Admin'ning hisob tahririni 409 ga aylantirmasin. To'g'ri kirish, parol
/// almashishi yoki <c>admin reset-password</c> qatorni o'chiradi.
/// </summary>
public sealed class LoginLockout
{
    public Guid InstallationId { get; set; }
    public Guid UserId { get; set; }
    /// <summary>Oxirgi muvaffaqiyatli kirishdan beri ketma-ket xato (birinchi qulfgacha).</summary>
    public int Failures { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    /// <summary>Oxirgi qulf muddati, daqiqa (0 — muvaffaqiyatli kirishdan beri qulf bo'lmagan). Qulf tugagach yangi xato — ikki barobar.</summary>
    public int LockMinutes { get; set; }
    /// <summary>Oxirgi band qilish yoki xato vaqti (yakunlanmagan band qilish shundan <c>AuthEndpoints.StaleReservation</c> o'tib eskiradi).</summary>
    public DateTimeOffset LastFailureAt { get; set; }
}

/// <summary>Seq hisoblagichi (bitta qator).</summary>
public sealed class SeqCounter
{
    public int Id { get; set; } = 1;
    public long Value { get; set; }
}

/// <summary>Server bazasi provayderi (config <c>Oylik:Database</c>).</summary>
public enum DatabaseProvider
{
    /// <summary>Prod (default): migratsiyalar shu provayder uchun.</summary>
    Postgres,

    /// <summary>Testlar / lokal sinov: sxema EnsureCreated bilan, migratsiyasiz.</summary>
    Sqlite,
}

public sealed partial class ServerDb(DbContextOptions<ServerDb> options) : DbContext(options)
{
    /// <summary><c>postgres</c> (yoki bo'sh) | <c>sqlite</c>; boshqa qiymat — xato (jim default emas).</summary>
    public static DatabaseProvider ParseProvider(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "postgres" or "postgresql" or "npgsql" => DatabaseProvider.Postgres,
        "sqlite" => DatabaseProvider.Sqlite,
        _ => throw new InvalidOperationException($"Oylik:Database noto'g'ri: '{value}' (postgres | sqlite)"),
    };

    public DbSet<Installation> Installations => Set<Installation>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<PairingCode> PairingCodes => Set<PairingCode>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<JoinCode> JoinCodes => Set<JoinCode>();
    public DbSet<EmployeeSnapshot> Employees => Set<EmployeeSnapshot>();
    public DbSet<AttendanceEvent> Events => Set<AttendanceEvent>();
    public DbSet<SeqCounter> Counters => Set<SeqCounter>();
    public DbSet<TerminalCommand> TerminalCommands => Set<TerminalCommand>();
    public DbSet<TerminalStatusRecord> TerminalStatuses => Set<TerminalStatusRecord>();
    public DbSet<EmployeeFace> EmployeeFaces => Set<EmployeeFace>();
    public DbSet<Terminal> Terminals => Set<Terminal>();
    public DbSet<TerminalTap> TerminalTaps => Set<TerminalTap>();
    public DbSet<ServerIdentity> ServerIdentities => Set<ServerIdentity>();
    public DbSet<EmployeeAlias> EmployeeAliases => Set<EmployeeAlias>();
    public DbSet<LoginLockout> LoginLockouts => Set<LoginLockout>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // Solishtiriladigan vaqtlar UTC ticks; Events.OccurredAt alohida — PostgreSQL'da timestamptz + offset ustuni.
        builder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();
        builder.Properties<DateTimeOffset?>().HaveConversion<UtcTicksConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Installation>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(200);
        });

        b.Entity<ApiKey>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.KeyHash).HasMaxLength(64).IsRequired();
            e.HasIndex(x => x.KeyHash).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200);
            e.HasIndex(x => x.InstallationId);
            e.Property(x => x.Kind).HasConversion<int>().HasDefaultValue(ClientKind.Desktop).HasSentinel((ClientKind)0);
            e.Property(x => x.MachineId).HasMaxLength(ApiKey.MachineIdMaxLength);
        });

        b.Entity<JoinCode>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(Api.PairingCodeLength).IsRequired();
            e.HasIndex(x => new { x.InstallationId, x.Code });
            // B4 (1c): mavjud (eski) kodlar — Desktop
            e.Property(x => x.Kind).HasConversion<int>().HasDefaultValue(ClientKind.Desktop).HasSentinel((ClientKind)0);
        });

        b.Entity<ServerIdentity>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever(); // HasData yo'q — qator ishga tushishda yoziladi
        });

        b.Entity<Device>(e =>
        {
            // Reja §0.4: Id o'rnatma ichida yagona — terminal (agent beradigan DeviceId) boshqa o'rnatmaga o'tsa ham qator ochiladi.
            e.HasKey(x => new { x.InstallationId, x.Id });
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            // telefon: SHA-256 hex (64); terminal: "terminal:{o'rnatma}:{id}" (74) — ikkalasi ham global unique
            e.Property(x => x.TokenHash).HasMaxLength(100).IsRequired();
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.Property(x => x.HardwareId).HasMaxLength(Device.HardwareIdMaxLength);
        });

        b.Entity<PairingCode>(e =>
        {
            e.Property(x => x.Code).HasMaxLength(Api.PairingCodeLength).IsRequired();
            e.HasIndex(x => new { x.InstallationId, x.Code });
        });

        b.Entity<EmployeeSnapshot>(e =>
        {
            e.HasKey(x => new { x.InstallationId, x.EmployeeId });
            e.Property(x => x.FullName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Note).HasMaxLength(100);
            e.Property(x => x.TabelNo).HasMaxLength(16);
            e.HasIndex(x => new { x.InstallationId, x.UpdatedAt });
        });

        b.Entity<AttendanceEvent>(e =>
        {
            // Seq bekor qilishda o'zgaradi, shuning uchun kalit — Id; Seq unique indeks.
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.Seq).IsUnique();
            e.HasIndex(x => new { x.InstallationId, x.Seq });
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(8);
            // OccurredAt = OccurredAtUtc + OccurredOffsetMinutes. PostgreSQL: haqiqiy timestamptz (konvensiyadagi UTC ticks emas);
            // SQLite (testlar): UTC ticks — saralash ham to'g'ri.
            e.Ignore(x => x.OccurredAt);
            var occurred = e.Property(x => x.OccurredAtUtc).HasColumnName("OccurredAt");
            if (Database.IsNpgsql())
                occurred.HasConversion((ValueConverter?)null).HasColumnType("timestamp with time zone");
            e.Property(x => x.VoidReason).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(200);
        });

        b.Entity<SeqCounter>(e => e.Property(x => x.Id).ValueGeneratedNever());

        b.Entity<TerminalCommand>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Type).HasConversion<int>();
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.Error).HasMaxLength(500);
            e.HasIndex(x => new { x.InstallationId, x.Status, x.CreatedAt });
            e.HasIndex(x => new { x.InstallationId, x.UpdatedAt });
        });

        b.Entity<TerminalStatusRecord>(e =>
        {
            e.HasKey(x => new { x.InstallationId, x.AgentId });
        });

        b.Entity<EmployeeFace>(e => e.HasKey(x => new { x.InstallationId, x.EmployeeId }));

        b.Entity<Terminal>(e =>
        {
            e.HasKey(x => new { x.InstallationId, x.Serial });
            e.Property(x => x.Serial).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(Oylik.Contracts.V2.ApiV2.MaxTerminalNameLength);
            e.Property(x => x.Mode).HasConversion<int>();
            e.Property(x => x.Model).HasMaxLength(100);
            e.Property(x => x.Firmware).HasMaxLength(100);
            e.Property(x => x.LastIp).HasMaxLength(100);
            e.Property(x => x.LastError).HasMaxLength(500);
            e.HasIndex(x => new { x.InstallationId, x.DeviceId });
        });

        b.Entity<TerminalTap>(e =>
        {
            e.HasKey(x => new { x.InstallationId, x.TerminalSerial, x.SerialNo, x.OccurredAt });
            e.Property(x => x.TerminalSerial).HasMaxLength(64);
            e.Property(x => x.EmployeeNo).HasMaxLength(32);
            e.Property(x => x.ButtonStatus).HasMaxLength(32);
            e.Property(x => x.Result).HasConversion<int>();
        });

        b.Entity<EmployeeAlias>(e =>
        {
            e.HasKey(x => new { x.InstallationId, x.AliasId });
            e.HasIndex(x => new { x.InstallationId, x.CreatedAt });
        });

        b.Entity<LoginLockout>(e => e.HasKey(x => new { x.InstallationId, x.UserId }));

        ConfigurePayroll(b);
    }

    private sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(
        v => v.UtcTicks,
        v => new DateTimeOffset(v, TimeSpan.Zero));
}

/// <summary>
/// `dotnet ef` uchun — migratsiyalar PostgreSQL uchun. Ulanish satri env <c>OYLIK_DESIGN_PG</c> dan (faqat
/// <c>database update</c> kabi bazaga ulanadigan buyruqlarga kerak; <c>migrations add</c> ulanmaydi).
/// </summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<ServerDb>
{
    public const string ConnectionVariable = "OYLIK_DESIGN_PG";

    public ServerDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ServerDb>()
            .UseNpgsql(Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } cs
                ? cs
                : "Host=localhost;Port=5432;Database=oylik;Username=oylik")
            .Options);
}
