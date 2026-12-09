using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Oylik.Contracts;
using Oylik.Data.Terminal;

namespace Oylik.Data.Agent;

// Bosqich 5 (zanjir, reja-zanjir.md 6.2): agentning O'Z bazasi — `OYLIK_HOME\agent.db`. Desktop bazasi (oylik.db) va
// PayrollService ishlatilmaydi. Bosqich 8 §1: SOZLAMA endi agent.json da (AgentConfigFile) va sirlar agent.secrets da
// (AgentSecrets); agent.db faqat HOLAT va KESH: Kompyuter ID/agent Id/server ID, kursorlar (har terminal uchun, TerminalCursors),
// outbox, xodim keshi, yozish belgilari, bayroqlar. Pul ma'lumoti yo'q.

/// <summary>Bitta qator (Id=1): holat va bayroqlar. v3 gacha sozlama ustunlari ham shu yerda edi — endi faqat migratsiyada o'qiladi.</summary>
public sealed class AgentState
{
    /// <summary>
    /// 2 — 6.1: <see cref="ServerId"/>; 3 — §0: <see cref="InitialLookBackDays"/>, <see cref="ImportConfirmed"/>; 4 — Bosqich 8 §1:
    /// sozlama agent.json/agent.secrets ga ko'chdi (<see cref="AgentStore.MigrateSettingsAsync"/>), kursorlar TerminalCursors jadvalida;
    /// 5 — Bosqich 8 §2–3: xom tanishlar outbox'i (<see cref="AgentTap"/>, eski jo'natilmagan voqealar ko'chadi), har terminal uchun
    /// yozuv/yuz belgilari (<see cref="TerminalEmployee"/>), kursor Epoch, lokal buyruqda terminal kaliti.
    /// Hammasi ALTER TABLE/CREATE TABLE bilan — kesh va kursorlar tozalanmaydi.
    /// 0.3.5 W: <see cref="TerminalCursor.PolledAt"/>, G6-lite: <see cref="TerminalEmployee.TerminalName"/> — versiya OSHIRILMADI: nullable ustun, eski agent (0.3.4) uni e'tiborsiz qoldiradi;
    /// versiya oshsa eski agentga qaytilganda baza «yangiroq» deb qayta yaratilib kursorlar yo'qolardi (30 kunlik qayta import).
    /// </summary>
    public const int CurrentSchemaVersion = 5;

    public int Id { get; set; } = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    // ---- Server holati (JOIN, Kind=Agent); manzillar — agent.json, kalit — agent.secrets ----
    public Guid? InstallationId { get; set; }
    public int TabelBase { get; set; }
    /// <summary>Serverdagi agent Id (ApiKey Id) — PUT status javobidan; buyruq TargetAgentId shu bilan solishtiriladi.</summary>
    public Guid? AgentId { get; set; }
    /// <summary>6.1: eslab qolingan server kimligi (health <c>serverId</c>) — birinchi muvaffaqiyatli ulanishda; boshqa ID'li manzilga kalit yuborilmaydi.</summary>
    public Guid? ServerId { get; set; }
    public bool RealtimeEnabled { get; set; } = true;
    public int PollingIntervalSeconds { get; set; } = 30;

    // ---- Kursorlar / vaqtlar ----
    /// <summary>Xodimlar pull kursori (server UpdatedAt, shu jumladan).</summary>
    public DateTimeOffset? EmployeesSyncedAt { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public DateTimeOffset? LastStatusReportAt { get; set; }

    /// <summary>UI tili (tray/sozlamalar oynasi): "uz-Latn" / "uz-Cyrl" / "ru".</summary>
    public string Language { get; set; } = "uz-Latn";

    /// <summary>
    /// LEGACY (§0.3): «Dastlabki import: N kun» endi agent.json da (<see cref="AgentConfig.InitialLookBackDays"/>, B4 G2). Ustun faqat
    /// bir martalik ko'chirishda o'qiladi (<see cref="AgentStore"/> ochilganda: standartdan farq qilsa → agent.json, keyin 30 ga qaytadi).
    /// </summary>
    public int InitialLookBackDays { get; set; } = AgentConfig.DefaultInitialLookBackDays;
    /// <summary>
    /// §0.2: serverdan xodimlar 0 bo'lsa («Kompyuter ID to'g'rimi?») terminaldan xodim/voqea importi foydalanuvchi
    /// Sozlamalarda «Davom et» bosmaguncha boshlanmaydi — bosilgach true; boshqa o'rnatmaga ulanishda qaytadan false.
    /// </summary>
    public bool ImportConfirmed { get; set; }

    // ---- v3 sozlama ustunlari (LEGACY): faqat migratsiyada o'qiladi, keyin tozalanadi; yangi kod ishlatmaydi ----
    public string? LocalServerUrl { get; set; }
    public string? ServerUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? TerminalUrl { get; set; }
    public string? TerminalPassword { get; set; }
    public bool TerminalEnabled { get; set; }
    public bool TerminalRequireConfirm { get; set; }
    public string? TerminalSerial { get; set; }
    public long TerminalLastSerial { get; set; }

    /// <summary>Legacy ustunlarda sozlama bor (v3 bazasi) — agent.json ga ko'chirish kerak.</summary>
    public bool HasLegacySettings => LocalServerUrl is { Length: > 0 } || ServerUrl is { Length: > 0 } || ApiKey is { Length: > 0 } || TerminalUrl is { Length: > 0 };

    /// <summary>O'zgarmas nusxa (ko'rsatish uchun).</summary>
    public AgentState Clone() => (AgentState)MemberwiseClone();
}

/// <summary>Bosqich 8: har terminalning voqea kursori — kalit <see cref="TerminalConfig.Key"/> (seriya; bilinmaguncha manzil).</summary>
public sealed class TerminalCursor
{
    public string Key { get; set; } = "";
    /// <summary>Terminaldan o'qilgan oxirgi voqea SerialNo.</summary>
    public long LastSerialNo { get; set; }
    /// <summary>§2.6: terminal tarixi tozalanib SerialNo qaytadan boshlansa — Epoch++ va kursor 0 (log uchun; kalitda OccurredAt bor — to'qnashuv yo'q).</summary>
    public int Epoch { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    /// <summary>
    /// 0.3.5 W: oxirgi muvaffaqiyatli poll (terminaldan voqealar o'qildi) — agent soati. Agent uzoq to'xtasa keyingi poll shu vaqtdan
    /// beri o'qiydi (2 kunlik oyna emas). Har pollda emas, oraliq bilan yoziladi.
    /// </summary>
    public DateTimeOffset? PolledAt { get; set; }
}

/// <summary>
/// Bosqich 8 §3: xodimning MA'LUM terminalga yozilgan holati — imzo (tabel|ism|faol) va yuz versiyasi. Har terminal alohida: yangi
/// terminal qo'shilsa unga hamma xodim/yuz to'liq yoziladi, boshqalariga tegilmaydi. (v4 gacha <see cref="AgentEmployee"/> ustunlarida
/// edi — v5 ga o'tishda faol terminal kalitiga ko'chadi.)
/// </summary>
public sealed class TerminalEmployee
{
    public string TerminalKey { get; set; } = "";
    public Guid EmployeeId { get; set; }
    public string? WrittenSignature { get; set; }
    public DateTimeOffset? FaceWrittenAt { get; set; }
    /// <summary>
    /// 0.3.5 G6-lite: terminaldagi ism — biz yozgandan keyin terminal qaytargani (kesishi, kirill/apostrofni o'zgartirishi mumkin) yoki
    /// importda terminalda bo'lgani. Terminaldagi joriy ism shunga teng bo'lsa — yozuv bizniki (qayta nomlash erkin). null — bilinmaydi
    /// (0.3.4 belgisi: <see cref="WrittenSignature"/> dagi ism ishlatiladi).
    /// </summary>
    public string? TerminalName { get; set; }
}

/// <summary>Server javobi (PostTapsResponse) bo'yicha tanish natijasi.</summary>
public enum TapOutcome
{
    Pending = 0,
    Accepted = 1,
    Duplicate = 2,
    /// <summary>Serverda yo'q tabel — xodim importidan keyin qayta yuboriladi (outbox'da qoladi).</summary>
    Unknown = 3,
    /// <summary>A10 takror / yuz tasdiqlanmagan — yozilmadi, lekin yetkazilgan.</summary>
    Skipped = 4,
}

/// <summary>
/// Bosqich 8 §2: xom tanish outbox'i — agent Keldi/Ketdi QARORINI CHIQARMAYDI, terminal voqeasini <c>TapDto</c> qilib serverga yuboradi.
/// Kalit (seriya, SerialNo, OccurredAt) — serverdagi idempotentlik bilan bir xil. <see cref="SentAt"/> null — hali yetkazilmagan
/// (<see cref="Outcome"/> Unknown bo'lsa xodim kelgach qayta).
/// </summary>
public sealed class AgentTap
{
    public string TerminalSerial { get; set; } = "";
    public long SerialNo { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    /// <summary>Terminaldagi xodim raqami (tabel) — matn, server xodimni topadi.</summary>
    public string EmployeeNo { get; set; } = "";
    /// <summary>Hikvision attendanceStatus (checkIn/checkOut/…); yo'q — null.</summary>
    public string? ButtonStatus { get; set; }
    public bool FaceOk { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public TapOutcome Outcome { get; set; }
    public int Attempts { get; set; }
}

/// <summary>Serverdan olingan xodim keshi (terminalga yozish uchun). Pul yo'q.</summary>
public sealed class AgentEmployee
{
    public Guid Id { get; set; }
    public int TabelNo { get; set; }
    public string FullName { get; set; } = "";
    public bool IsActive { get; set; }
    /// <summary>Server UpdatedAt.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>Terminalga oxirgi yozilgan holat imzosi (<see cref="Signature"/>); null — hali yozilmagan.</summary>
    public string? WrittenSignature { get; set; }
    /// <summary>Serverdagi yuz versiyasi (EmployeeFace.UpdatedAt) — bilinsa.</summary>
    public DateTimeOffset? FaceUpdatedAt { get; set; }
    /// <summary>Terminalga yozilgan yuz versiyasi.</summary>
    public DateTimeOffset? FaceWrittenAt { get; set; }

    public string Signature => $"{TabelNo}|{FullName}|{IsActive}";
    public bool NeedsTerminalWrite => TabelNo > 0 && WrittenSignature != Signature;
    public bool NeedsFaceWrite => TabelNo > 0 && IsActive && FaceUpdatedAt is { } at && (FaceWrittenAt is null || FaceWrittenAt < at);
    public string EmployeeNo => TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Terminaldan yozilgan davomat voqeasi: serverga jo'natish navbati (outbox) + Keldi/Ketdi almashinuvi tarixi.</summary>
public sealed class AgentEvent
{
    /// <summary>Deterministik (<see cref="AgentAttendance.EventId"/>: eski desktop importi bilan bir xil) — server takrorni rad etadi.</summary>
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public int TabelNo { get; set; }
    public AttendanceType Type { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public long TerminalSerialNo { get; set; }
    /// <summary>Bosqich 8: voqea qaysi terminaldan (seriya) — DeviceId shundan; eski qatorlarda null (faol terminal olinadi).</summary>
    public string? TerminalSerial { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>null — hali serverga yetmagan.</summary>
    public DateTimeOffset? SentAt { get; set; }
}

/// <summary>
/// Bajarilgan/bajarilayotgan buyruqlar jurnali (diagnostika; takror bajarilmasin). Bosqich 8 §6: <see cref="Local"/> — agent oynasidan
/// berilgan buyruq (serverga natija yuborilmaydi): oyna qatorni yozadi, sikl keyingi tick'da bajaradi (tray alohida jarayonda bo'lsa ham —
/// baza orqali), natija shu qatorda (<see cref="ResultBase64"/> — yuz olishda rasm).
/// </summary>
public sealed class AgentCommandLog
{
    public Guid Id { get; set; }
    public TerminalCommandType Type { get; set; }
    public Guid? EmployeeId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public bool Done { get; set; }
    public string? Error { get; set; }
    public bool Local { get; set; }
    public string? ResultBase64 { get; set; }
    /// <summary>§6: lokal buyruq qaysi terminalga (<see cref="TerminalConfig.Key"/>); null — faol/hammasi (UploadFace — hammasiga).</summary>
    public string? TerminalKey { get; set; }
}

public sealed class AgentDbContext(DbContextOptions<AgentDbContext> options) : DbContext(options)
{
    public DbSet<AgentState> State => Set<AgentState>();
    public DbSet<TerminalCursor> Cursors => Set<TerminalCursor>();
    public DbSet<TerminalEmployee> TerminalEmployees => Set<TerminalEmployee>();
    public DbSet<AgentTap> Taps => Set<AgentTap>();
    public DbSet<AgentEmployee> Employees => Set<AgentEmployee>();
    public DbSet<AgentEvent> Events => Set<AgentEvent>();
    public DbSet<AgentCommandLog> Commands => Set<AgentCommandLog>();

    public static DbContextOptions<AgentDbContext> CreateOptions(string dbPath) =>
        new DbContextOptionsBuilder<AgentDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = dbPath, DefaultTimeout = 30 }.ToString())
            .Options;

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        builder.Properties<DateTimeOffset>().HaveConversion<UtcTicks>();
        builder.Properties<DateTimeOffset?>().HaveConversion<UtcTicks>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AgentState>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Ignore(x => x.HasLegacySettings);
        });
        b.Entity<TerminalCursor>(e =>
        {
            e.ToTable("TerminalCursors");
            e.HasKey(x => x.Key);
        });
        b.Entity<TerminalEmployee>(e =>
        {
            e.ToTable("TerminalEmployees");
            e.HasKey(x => new { x.TerminalKey, x.EmployeeId });
        });
        b.Entity<AgentTap>(e =>
        {
            e.ToTable("Taps");
            e.HasKey(x => new { x.TerminalSerial, x.SerialNo, x.OccurredAt });
            e.HasIndex(x => x.SentAt);
        });
        b.Entity<AgentEmployee>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.FullName).HasMaxLength(100).IsRequired();
            e.HasIndex(x => x.TabelNo);
            e.Ignore(x => x.Signature);
            e.Ignore(x => x.NeedsTerminalWrite);
            e.Ignore(x => x.NeedsFaceWrite);
            e.Ignore(x => x.EmployeeNo);
        });
        b.Entity<AgentEvent>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.SentAt);
            e.HasIndex(x => new { x.EmployeeId, x.OccurredAt });
        });
        b.Entity<AgentCommandLog>(e => e.Property(x => x.Id).ValueGeneratedNever());
    }

    private sealed class UtcTicks() : ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
}

/// <summary>
/// Agentning saqlash qatlami: agent.db (holat/kesh — bitta DbContext, ketma-ket semafor), <see cref="Config"/> (agent.json) va
/// <see cref="Secrets"/> (agent.secrets) — hammasi bitta papkada. Agent sikli (fon oqimi) va «Sozlamalar» oynasi (UI oqimi) bitta
/// nusxani ulashadi. <see cref="StateChanged"/> — sozlama/holat saqlandi yoki agent.json tashqaridan o'zgardi (sikl darhol uyg'onadi).
/// </summary>
public sealed class AgentStore : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private readonly Action<string> _log;
    private AgentDbContext? _db;
    private AgentState _state = new();
    private bool _configHooked;

    public AgentStore(AppPaths paths, Action<string>? log = null) : this(PathOf(paths), log) { }

    public AgentStore(string dbPath, Action<string>? log = null)
    {
        _path = dbPath;
        _log = log ?? (_ => { });
        Directory = Path.GetDirectoryName(Path.GetFullPath(dbPath))!;
        Secrets = new AgentSecrets(Directory, _log);
        ConfigFile = new AgentConfigFile(Directory, Secrets, _log);
    }

    public static string PathOf(AppPaths paths) => Path.Combine(paths.Root, "agent.db");

    public string DbPath => _path;

    /// <summary>agent.db, agent.json, agent.secrets turgan papka.</summary>
    public string Directory { get; }

    public bool IsOpen => _db is not null;

    /// <summary>Oxirgi o'qilgan/saqlangan holat (o'zgarmas nusxa: ko'rsatish uchun; o'zgartirish — <see cref="UpdateStateAsync"/>).</summary>
    public AgentState State => Volatile.Read(ref _state);

    /// <summary>Bosqich 8: agent.json (yagona sozlama manbai) — joriy to'g'ri sozlama.</summary>
    public AgentConfig Config => ConfigFile.Current;

    public AgentConfigFile ConfigFile { get; }

    /// <summary>Sirlar: server API kaliti, terminal parollari (DPAPI LocalMachine).</summary>
    public AgentSecrets Secrets { get; }

    /// <summary>agent.json xatosi (bitta qator) — tray/oyna uchun; null — fayl to'g'ri.</summary>
    public string? ConfigError => ConfigFile.ErrorText;

    /// <summary>Server sozlangan: manzil (agent.json) va kalit (agent.secrets) bor.</summary>
    public bool ServerConfigured => Config.Server.HasUrl && Secrets.ServerApiKey is not null;

    /// <summary>Sozlama/holat saqlandi yoki agent.json o'zgardi (qaysi oqimdan bo'lsa ham) — sikl uyg'onadi.</summary>
    public event Action? StateChanged;

    /// <summary>agent.json xato (tashqi tahrir) — oxirgi to'g'ri sozlama bilan davom; tray ko'rsatsin.</summary>
    public event Action<IReadOnlyList<AgentConfigError>>? ConfigFailed;

    /// <summary>
    /// Bazani ochadi/yaratadi (EnsureCreated, WAL, yetishmagan ustun/jadvallar), agent.json ni o'qiydi (yo'q bo'lsa v3 sozlamasidan
    /// ko'chiradi yoki bo'sh andoza yozadi), sxema faylini yoniga qo'yadi, kuzatuvni yoqadi.
    /// </summary>
    public async Task OpenAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var db = new AgentDbContext(AgentDbContext.CreateOptions(_path));
            await db.Database.EnsureCreatedAsync(ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
            await EnsureSchemaAdditionsAsync(db, ct);
            var state = await db.State.FirstOrDefaultAsync(ct);
            var upgradedFrom = state?.SchemaVersion ?? AgentState.CurrentSchemaVersion;
            if (state is null)
            {
                state = new AgentState();
                db.State.Add(state);
                await db.SaveChangesAsync(ct);
            }
            else if (state.SchemaVersion is >= 1 and < AgentState.CurrentSchemaVersion)
            {
                // 1 → … → 5: faqat ustun/jadval qo'shildi (yuqorida, standart qiymat bilan) — kesh va kursorlar qoladi.
                state.SchemaVersion = AgentState.CurrentSchemaVersion;
                await db.SaveChangesAsync(ct);
            }
            else if (state.SchemaVersion != AgentState.CurrentSchemaVersion)
            {
                // Yangiroq agent yozgan baza — tozalab qayta yaratamiz; holat (Kompyuter ID, server ID, bayroqlar) qoladi, kursorlar boshidan.
                var keep = Clone(state);
                await db.DisposeAsync();
                SqliteConnection.ClearAllPools();
                File.Delete(_path);
                db = new AgentDbContext(AgentDbContext.CreateOptions(_path));
                await db.Database.EnsureCreatedAsync(ct);
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
                keep.SchemaVersion = AgentState.CurrentSchemaVersion;
                keep.EmployeesSyncedAt = null;
                db.State.Add(keep);
                await db.SaveChangesAsync(ct);
                state = keep;
            }
            _db?.Dispose();
            _db = db;
            Volatile.Write(ref _state, Clone(state));

            await LoadConfigAsync(db, state, ct);
            if (upgradedFrom is >= 1 and <= 4)
                await MigrateToV5Async(db, ct);
            await MigrateLookBackAsync(db, state, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// v4 → v5: (a) xodimning yozuv/yuz belgilari (AgentEmployee ustunlari) faol terminal kalitiga (<see cref="TerminalEmployee"/>)
    /// ko'chadi — mavjud terminal qayta yozilmaydi; (b) outbox'dagi jo'natilmagan voqealar (<see cref="AgentEvent"/>) xom tanishga
    /// (<see cref="AgentTap"/>) aylanadi — tugma holati agent qaroridan (In → checkIn, Out → checkOut; serverda rejim hal qiladi,
    /// o'tish davri takrori server tomonida). Eski ustunlar/jadval qoladi, o'qilmaydi.
    /// </summary>
    private async Task MigrateToV5Async(AgentDbContext db, CancellationToken ct)
    {
        var active = ConfigFile.Current.ActiveTerminal;
        var marked = await db.Employees.Where(e => e.WrittenSignature != null || e.FaceWrittenAt != null).ToListAsync(ct);
        var moved = 0;
        if (active is not null && marked.Count > 0 && !await db.TerminalEmployees.AnyAsync(t => t.TerminalKey == active.Key, ct))
        {
            foreach (var e in marked)
                db.TerminalEmployees.Add(new TerminalEmployee { TerminalKey = active.Key, EmployeeId = e.Id, WrittenSignature = e.WrittenSignature, FaceWrittenAt = e.FaceWrittenAt });
            moved = marked.Count;
        }
        var unsent = await db.Events.Where(e => e.SentAt == null).OrderBy(e => e.TerminalSerialNo).ToListAsync(ct);
        var taps = 0;
        foreach (var e in unsent)
        {
            var serial = e.TerminalSerial is { Length: > 0 } own ? own : active?.Serial ?? "";
            if (serial.Length == 0)
                continue; // qaysi terminaldan ekani noma'lum — yuborib bo'lmaydi (log quyida)
            if (await db.Taps.FindAsync([serial, e.TerminalSerialNo, e.OccurredAt], ct) is not null)
                continue;
            db.Taps.Add(new AgentTap
            {
                TerminalSerial = serial, SerialNo = e.TerminalSerialNo, OccurredAt = e.OccurredAt,
                EmployeeNo = e.TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ButtonStatus = e.Type == AttendanceType.In ? "checkIn" : "checkOut", FaceOk = true, CreatedAt = e.CreatedAt,
            });
            e.SentAt = e.CreatedAt; // eski outbox yopildi — endi tap outbox'ida
            taps++;
        }
        if (moved > 0 || taps > 0 || unsent.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            _log($"agent.db v5: {moved} xodim belgisi faol terminalga ko'chdi, {taps} jo'natilmagan voqea xom tanishga aylandi{(unsent.Count > taps ? $", {unsent.Count - taps} ta terminalsiz voqea tashlandi" : "")}");
        }
    }

    /// <summary>
    /// B4 (G2): «Dastlabki import» agent.db dan agent.json ga — bir marta: State qiymati standartdan farq qilsa va agent.json to'g'ri o'qilgan
    /// bo'lsa qiymat (0–30 ga qisilib) yoziladi, ustun standartga qaytadi. Versiya oshirilmaydi — eski agent bazani qayta yaratmaydi.
    /// </summary>
    private async Task MigrateLookBackAsync(AgentDbContext db, AgentState state, CancellationToken ct)
    {
        if (state.InitialLookBackDays == AgentConfig.DefaultInitialLookBackDays || ConfigFile.ErrorText is not null)
            return;
        var days = Math.Clamp(state.InitialLookBackDays, 0, AgentConfig.MaxInitialLookBackDays);
        ConfigFile.Save(ConfigFile.Current.WithInitialLookBackDays(days));
        _log($"«Dastlabki import» agent.json ga ko'chdi: initialLookBackDays = {days}{(days != state.InitialLookBackDays ? $" (bazada {state.InitialLookBackDays} edi, chegara 0–{AgentConfig.MaxInitialLookBackDays})" : "")}");
        state.InitialLookBackDays = AgentConfig.DefaultInitialLookBackDays;
        await db.SaveChangesAsync(ct);
        Volatile.Write(ref _state, Clone(state));
    }

    /// <summary>agent.json: o'qish; yo'q bo'lsa v3 sozlamasini ko'chirish (yoki bo'sh andoza); xato — log, bo'sh/oxirgi sozlama bilan davom.</summary>
    private async Task LoadConfigAsync(AgentDbContext db, AgentState state, CancellationToken ct)
    {
        var load = ConfigFile.Load();
        if (load.Missing)
        {
            if (state.HasLegacySettings)
                await MigrateSettingsAsync(db, state, ct);
            else
            {
                ConfigFile.Save(AgentConfig.Empty); // andoza — odam/AI ko'rsin
                _log($"{AgentConfigFile.FileName} yaratildi (bo'sh andoza): {ConfigFile.Path}");
            }
        }
        else if (!load.Ok)
        {
            foreach (var e in load.Errors)
                _log(e.ToString());
            _log($"{AgentConfigFile.FileName} xato — {(ConfigFile.Current.Terminals.Count == 0 && !ConfigFile.Current.Server.HasUrl ? "sozlamasiz" : "oxirgi to'g'ri sozlama bilan")} davom etiladi");
        }
        else if (state.HasLegacySettings)
        {
            // agent.json allaqachon bor (odam/o'rnatuvchi yozgan) — sozlama undan; eski bazadagi kursor (va yo'q parol) yo'qolmasin (F2),
            // so'ng v3 ustunlari tozalanadi (sirlar bazada qolmasin).
            await AdoptLegacyCursorAsync(db, state, ct);
            await ClearLegacyAsync(db, ct);
        }
        ConfigFile.EnsureSchemaFile();
        if (!_configHooked)
        {
            _configHooked = true;
            ConfigFile.Changed += _ => StateChanged?.Invoke();
            ConfigFile.Failed += errors => ConfigFailed?.Invoke(errors);
            ConfigFile.StartWatching();
        }
    }

    /// <summary>
    /// Bosqich 8 §1: v3 agent.db sozlamasi (bitta terminal, manzillar, kalit) → agent.json + agent.secrets; kursor → TerminalCursors
    /// (seriya bo'yicha; seriya bilinmasa manzil kaliti bilan — birinchi ulanishda ko'chadi). Rejim: RequireConfirm → button, aks holda auto;
    /// nom «Terminal 1». DPAPI CurrentUser kalit/parol shu hisobda ochilmasa — ko'chmaydi (qaytadan kiritiladi). Keyin legacy ustunlar tozalanadi.
    /// </summary>
    public async Task MigrateSettingsAsync(AgentDbContext db, AgentState state, CancellationToken ct)
    {
        var config = AgentConfig.Empty.WithServer(state.LocalServerUrl, state.ServerUrl);
        var notes = new List<string>();
        if (SecretProtector.Unprotect(state.ApiKey) is { Length: > 0 } apiKey)
            Secrets.SetServerApiKey(apiKey);
        else if (state.ApiKey is { Length: > 0 })
            notes.Add("server kaliti shu hisobda ochilmadi — qaytadan ulanish kerak");

        if (state.TerminalUrl is { Length: > 0 } url)
        {
            var terminal = new TerminalConfig
            {
                Serial = state.TerminalSerial ?? "",
                Name = TerminalConfig.DefaultName(1),
                Url = url,
                Mode = state.TerminalRequireConfirm ? TerminalMode.Button : TerminalMode.Auto,
                Enabled = state.TerminalEnabled,
            };
            config = config.WithTerminal(terminal);
            var key = config.Terminals[0].Key;
            if (SecretProtector.Unprotect(state.TerminalPassword) is { Length: > 0 } password)
                Secrets.SetTerminalPassword(key, password);
            else if (state.TerminalPassword is { Length: > 0 })
                notes.Add("terminal paroli shu hisobda ochilmadi — qaytadan kiritiladi");
            if (state.TerminalLastSerial > 0)
            {
                db.Cursors.Add(new TerminalCursor { Key = key, LastSerialNo = state.TerminalLastSerial, UpdatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(ct);
            }
        }
        try
        {
            ConfigFile.Save(config);
        }
        catch (AgentConfigException ex)
        {
            _log($"v3 sozlamasini {AgentConfigFile.FileName} ga ko'chirib bo'lmadi: {ex.Message}");
            return;
        }
        await ClearLegacyAsync(db, ct);
        _log($"Sozlama agent.db dan {AgentConfigFile.FileName} ga ko'chirildi ({config.Terminals.Count} terminal{(notes.Count > 0 ? "; " + string.Join("; ", notes) : "")})");
    }

    /// <summary>
    /// 0.3.5 F2: agent.json birinchi ishga tushishdan OLDIN bor (yaroqli), agent.db esa eski (v3 ustunlari) — sozlama agent.json dan (ustun),
    /// lekin eski bazadagi terminal kursori yo'qolmaydi. Kursorsiz dastlabki import (30 kun) eski tanishlarni qayta yuborardi, voqea Id
    /// formulasi o'zgargani uchun serverda ular YANGI voqea bo'lib yaratilardi. Kursor kaliti: eski seriya bilinsa — seriya (agent.json dagi
    /// terminal seriyasi hali aniqlanmagan bo'lsa ham: birinchi ulanishda manzil kaliti seriyaga ko'chganda shu kursor topiladi; boshqa
    /// qurilma bo'lsa — unga tegmaydi); bilinmasa — shu manzildagi agent.json terminali, u ham yo'q bo'lsa eski manzil kaliti. Bazada
    /// kattaroq kursor bo'lsa — o'sha qoladi. Terminal paroli — faqat mos agent.json terminalida agent.secrets'da parol yo'q bo'lsa.
    /// Server kaliti ko'chmaydi: agent.json serveri boshqa bo'lishi mumkin; kalitsiz agent Sozlamalar → Server bilan qayta ulanadi.
    /// </summary>
    private async Task AdoptLegacyCursorAsync(AgentDbContext db, AgentState state, CancellationToken ct)
    {
        var serial = state.TerminalSerial?.Trim() ?? "";
        var url = state.TerminalUrl is { Length: > 0 } u ? HikTerminalClient.NormalizeUrl(u) : "";
        var terminals = ConfigFile.Current.Terminals;
        var match = serial.Length > 0 ? terminals.FirstOrDefault(t => t.Serial == serial) : null;
        match ??= url.Length > 0 ? terminals.FirstOrDefault(t => t.Url == url && (t.Serial.Length == 0 || serial.Length == 0)) : null;
        var notes = new List<string>();
        if (state.TerminalLastSerial > 0 && (serial.Length > 0 || url.Length > 0))
        {
            var key = serial.Length > 0 ? serial : match?.Key ?? TerminalConfig.KeyOf("", url);
            await UpsertCursorAsync(db, key, state.TerminalLastSerial, force: false, ct);
            notes.Add($"kursor {state.TerminalLastSerial} saqlandi ({match?.Name ?? "agent.json da mos terminal hali yo'q"})");
        }
        if (match is not null && state.TerminalPassword is { Length: > 0 } && Secrets.GetTerminalPassword(match.Key) is null)
        {
            if (SecretProtector.Unprotect(state.TerminalPassword) is { Length: > 0 } password)
            {
                Secrets.SetTerminalPassword(match.Key, password);
                notes.Add($"terminal paroli ko'chirildi ({match.Name})");
            }
            else
                notes.Add("terminal paroli shu hisobda ochilmadi — qaytadan kiritiladi");
        }
        if (state.ApiKey is { Length: > 0 } && Secrets.ServerApiKey is null)
            notes.Add("server kaliti ko'chirilmadi (sozlama agent.json dan) — Sozlamalar → Server orqali ulaning");
        if (notes.Count > 0)
            _log($"{AgentConfigFile.FileName} bor — eski agent.db dan: {string.Join("; ", notes)}");
    }

    private async Task ClearLegacyAsync(AgentDbContext db, CancellationToken ct)
    {
        var row = await db.State.SingleAsync(ct);
        row.LocalServerUrl = null;
        row.ServerUrl = null;
        row.ApiKey = null;
        row.TerminalUrl = null;
        row.TerminalPassword = null;
        row.TerminalEnabled = false;
        row.TerminalRequireConfirm = false;
        row.TerminalSerial = null;
        row.TerminalLastSerial = 0;
        await db.SaveChangesAsync(ct);
        Volatile.Write(ref _state, Clone(row));
    }

    private AgentDbContext Db => _db ?? throw new InvalidOperationException("AgentStore ochilmagan (OpenAsync).");

    /// <summary>
    /// Holatni o'zgartirib saqlaydi; <see cref="StateChanged"/> chaqiriladi. Qator avval bazadan qayta o'qiladi: boshqa jarayon (xizmat ↔ tray)
    /// yozgan ustunlar eskirgan nusxa ustidan o'zgartirilmasin — EF faqat o'zgargan ustunlarni yozadi, eskirgan nusxada esa «null → null»
    /// o'zgarish emas (bazadagi qiymat qolib ketardi).
    /// </summary>
    public async Task UpdateStateAsync(Action<AgentState> change, CancellationToken ct = default)
    {
        await RunAsync(async db =>
        {
            var row = await FreshStateRowAsync(db, ct);
            change(row);
            await db.SaveChangesAsync(ct);
            Volatile.Write(ref _state, Clone(row));
        }, ct);
        StateChanged?.Invoke();
    }

    /// <summary>Holat qatori — EF kuzatayotgan nusxa bazadagi joriy qiymatlar bilan (boshqa jarayon yozgan bo'lishi mumkin).</summary>
    private static async Task<AgentState> FreshStateRowAsync(AgentDbContext db, CancellationToken ct)
    {
        var row = await db.State.SingleAsync(ct);
        await db.Entry(row).ReloadAsync(ct);
        return row;
    }

    /// <summary>
    /// Bosqich 8 §4: boshqa jarayon (tray — Sozlamalar oynasi) agent.db/agent.secrets ga yozgan bo'lishi mumkin — holat qatori bazadan
    /// qayta o'qiladi (EF kuzatuvi ham yangilanadi), sirlar qayta yuklanadi. Xizmat har tick boshida chaqiradi. StateChanged yo'q.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await RunAsync(async db =>
        {
            var row = await FreshStateRowAsync(db, ct);
            Volatile.Write(ref _state, Clone(row));
        }, ct);
        Secrets.Reload();
    }

    /// <summary>Kursor/vaqt kabi ichki yangilanish — <see cref="StateChanged"/> chaqirilmaydi (sikl o'zi yozdi).</summary>
    public Task UpdateCursorAsync(Action<AgentState> change, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var row = await db.State.SingleAsync(ct);
            change(row);
            await db.SaveChangesAsync(ct);
            Volatile.Write(ref _state, Clone(row));
        }, ct);

    /// <summary>
    /// agent.json ni o'zgartirib saqlaydi (validatsiya — <see cref="AgentConfigException"/>); <see cref="StateChanged"/> ConfigFile.Changed
    /// orqali chaqiriladi. Qaytaradi normallangan sozlamani.
    /// </summary>
    public Task<AgentConfig> SaveConfigAsync(Func<AgentConfig, AgentConfig> change, CancellationToken ct = default) =>
        RunAsync(_ => Task.FromResult(ConfigFile.Save(change(Config))), ct);

    /// <summary>Ixtiyoriy amal (o'qish/yozish) — semafor ostida.</summary>
    public async Task<T> RunAsync<T>(Func<AgentDbContext, Task<T>> action, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await action(Db);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task RunAsync(Func<AgentDbContext, Task> action, CancellationToken ct = default) =>
        RunAsync(async db => { await action(db); return true; }, ct);

    // ---------- Terminal kursorlari ----------

    /// <summary>Terminal kursori (oxirgi o'qilgan SerialNo); yo'q — 0 (dastlabki import).</summary>
    public Task<long> GetCursorAsync(string key, CancellationToken ct = default) =>
        RunAsync(async db => (await db.Cursors.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct))?.LastSerialNo ?? 0, ct);

    public Task SetCursorAsync(string key, long lastSerialNo, CancellationToken ct = default) =>
        RunAsync(db => UpsertCursorAsync(db, key, lastSerialNo, force: true, ct), ct);

    public Task<TerminalCursor?> GetCursorRowAsync(string key, CancellationToken ct = default) =>
        RunAsync(db => db.Cursors.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct), ct);

    /// <summary>
    /// 0.3.5 W: terminaldan voqealar muvaffaqiyatli o'qildi — vaqtni kursor qatoriga yozadi. Qator yo'q bo'lsa (kursor 0) yozilmaydi:
    /// kursorsiz terminal qayta ishga tushganda baribir dastlabki import qiladi.
    /// </summary>
    public Task MarkPolledAsync(string key, DateTimeOffset at, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var n = await db.Cursors.Where(c => c.Key == key).ExecuteUpdateAsync(s => s.SetProperty(c => c.PolledAt, at), ct);
            db.ChangeTracker.Clear();
            return n;
        }, ct);

    /// <summary>§2.6: terminal tarixi tozalangan (SerialNo kamaydi) — Epoch++, kursor 0. Qaytaradi yangi Epoch.</summary>
    public Task<int> ResetCursorEpochAsync(string key, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var row = await db.Cursors.FindAsync([key], ct);
            if (row is null)
            {
                row = new TerminalCursor { Key = key };
                db.Cursors.Add(row);
            }
            row.Epoch++;
            row.LastSerialNo = 0;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return row.Epoch;
        }, ct);

    /// <summary>
    /// B4 (G1): boshqa o'rnatmaga o'tish — har kursorda Epoch++, <see cref="TerminalCursor.LastSerialNo"/> SAQLANADI (oldingi voqealar
    /// qayta o'qilmaydi). Qaytaradi kursorlar sonini.
    /// </summary>
    public Task<int> BumpCursorEpochsAsync(CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var n = await db.Cursors.ExecuteUpdateAsync(s => s.SetProperty(c => c.Epoch, c => c.Epoch + 1), ct);
            db.ChangeTracker.Clear();
            return n;
        }, ct);

    /// <summary>Seriya bilingach: manzil kaliti ostidagi kursor seriya kalitiga ko'chadi (seriyada kursor bor bo'lsa kattasi qoladi).</summary>
    public Task RenameCursorAsync(string oldKey, string newKey, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (oldKey == newKey)
                return;
            var old = await db.Cursors.FindAsync([oldKey], ct);
            if (old is null)
                return;
            db.Cursors.Remove(old);
            await UpsertCursorAsync(db, newKey, old.LastSerialNo, force: false, ct);
        }, ct);

    public Task RemoveCursorAsync(string key, CancellationToken ct = default) =>
        RunAsync(async db => { var n = await db.Cursors.Where(c => c.Key == key).ExecuteDeleteAsync(ct); db.ChangeTracker.Clear(); return n; }, ct);

    private static async Task UpsertCursorAsync(AgentDbContext db, string key, long lastSerialNo, bool force, CancellationToken ct)
    {
        var row = await db.Cursors.FindAsync([key], ct);
        if (row is null)
            db.Cursors.Add(new TerminalCursor { Key = key, LastSerialNo = lastSerialNo, UpdatedAt = DateTimeOffset.UtcNow });
        else if (force || lastSerialNo > row.LastSerialNo)
        {
            row.LastSerialNo = lastSerialNo;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    // ---------- Xodimlar ----------

    public Task<List<AgentEmployee>> GetEmployeesAsync(CancellationToken ct = default) =>
        RunAsync(db => db.Employees.AsNoTracking().OrderBy(e => e.TabelNo).ToListAsync(ct), ct);

    /// <summary>Serverdan kelganlarni keshga (upsert). Yangi/o'zgargan xodim terminalga qayta yoziladi (imzo farqi).</summary>
    public Task<int> UpsertEmployeesAsync(IEnumerable<EmployeeDto> remote, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var changed = 0;
            foreach (var d in remote)
            {
                var row = await db.Employees.FindAsync([d.Id], ct);
                var tabel = Sync.ServerClient.ParseTabelNo(d.TabelNo) ?? 0;
                if (row is null)
                {
                    db.Employees.Add(new AgentEmployee { Id = d.Id, TabelNo = tabel, FullName = d.FullName, IsActive = d.IsActive, UpdatedAt = d.UpdatedAt });
                    changed++;
                    continue;
                }
                if (row.TabelNo == tabel && row.FullName == d.FullName && row.IsActive == d.IsActive && row.UpdatedAt == d.UpdatedAt)
                    continue;
                row.TabelNo = tabel;
                row.FullName = d.FullName;
                row.IsActive = d.IsActive;
                row.UpdatedAt = d.UpdatedAt;
                changed++;
            }
            if (changed > 0)
                await db.SaveChangesAsync(ct);
            return changed;
        }, ct);

    public Task MarkEmployeeWrittenAsync(Guid id, string signature, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (await db.Employees.FindAsync([id], ct) is { } row)
            {
                row.WrittenSignature = signature;
                await db.SaveChangesAsync(ct);
            }
        }, ct);

    public Task MarkFaceWrittenAsync(Guid id, DateTimeOffset version, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (await db.Employees.FindAsync([id], ct) is { } row)
            {
                row.FaceUpdatedAt = version;
                row.FaceWrittenAt = version;
                await db.SaveChangesAsync(ct);
            }
        }, ct);

    /// <summary>Terminalga qayta yozish kerak (PushAll / WipeUsers / terminal almashdi): barcha imzolar va yuz belgilari tozalanadi.</summary>
    public Task ResetTerminalWritesAsync(CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            await db.Employees.ExecuteUpdateAsync(s => s.SetProperty(e => e.WrittenSignature, (string?)null).SetProperty(e => e.FaceWrittenAt, (DateTimeOffset?)null), ct);
            db.ChangeTracker.Clear();
        }, ct);

    /// <summary>
    /// Bosqich 8 §0.1: boshqa o'rnatmaga ulanganda xodim keshi (yozuv/yuz belgilari bilan) butunlay tozalanadi — eski o'rnatma
    /// xodimlari «takroriy tabel» bo'lib qolmasin. Voqealar va terminal kursori tegilmaydi. Qaytaradi: o'chirilgan qatorlar.
    /// </summary>
    public Task<int> ClearEmployeesAsync(CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            await db.TerminalEmployees.ExecuteDeleteAsync(ct);
            var n = await db.Employees.ExecuteDeleteAsync(ct);
            db.ChangeTracker.Clear(); // ExecuteDelete kuzatuvni yangilamaydi — eski nusxalar keyingi FindAsync'da aldamasin
            return n;
        }, ct);

    // ---------- Bosqich 8 §3: har terminal uchun yozuv/yuz belgilari ----------

    /// <summary>Terminalning belgilari: xodim Id → (imzo, yuz versiyasi).</summary>
    public Task<Dictionary<Guid, TerminalEmployee>> GetTerminalMarksAsync(string terminalKey, CancellationToken ct = default) =>
        RunAsync(async db => (await db.TerminalEmployees.AsNoTracking().Where(t => t.TerminalKey == terminalKey).ToListAsync(ct)).ToDictionary(t => t.EmployeeId), ct);

    public Task MarkTerminalWrittenAsync(string terminalKey, Guid employeeId, string signature, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var row = await db.TerminalEmployees.FindAsync([terminalKey, employeeId], ct);
            if (row is null)
                db.TerminalEmployees.Add(new TerminalEmployee { TerminalKey = terminalKey, EmployeeId = employeeId, WrittenSignature = signature });
            else
                row.WrittenSignature = signature;
            await db.SaveChangesAsync(ct);
        }, ct);

    /// <summary>G6-lite: terminaldagi ism (yozuvdan keyin o'qilgan / importdagi); null — foydalanuvchi terminaldan o'chirildi.</summary>
    public Task MarkTerminalNameAsync(string terminalKey, Guid employeeId, string? name, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var row = await db.TerminalEmployees.FindAsync([terminalKey, employeeId], ct);
            if (row is null)
                db.TerminalEmployees.Add(new TerminalEmployee { TerminalKey = terminalKey, EmployeeId = employeeId, TerminalName = name });
            else
                row.TerminalName = name;
            await db.SaveChangesAsync(ct);
        }, ct);

    /// <param name="version">null — yuz belgisi tozalanadi (terminaldan o'chirildi).</param>
    public Task MarkTerminalFaceAsync(string terminalKey, Guid employeeId, DateTimeOffset? version, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var row = await db.TerminalEmployees.FindAsync([terminalKey, employeeId], ct);
            if (row is null)
                db.TerminalEmployees.Add(new TerminalEmployee { TerminalKey = terminalKey, EmployeeId = employeeId, FaceWrittenAt = version });
            else
                row.FaceWrittenAt = version;
            await db.SaveChangesAsync(ct);
        }, ct);

    /// <summary>Terminal qayta yoziladi (PushAll / WipeUsers / qurilma almashdi): shu terminal belgilarining hammasi o'chadi.</summary>
    public Task ResetTerminalMarksAsync(string terminalKey, CancellationToken ct = default) =>
        RunAsync(async db => { var n = await db.TerminalEmployees.Where(t => t.TerminalKey == terminalKey).ExecuteDeleteAsync(ct); db.ChangeTracker.Clear(); return n; }, ct);

    /// <summary>Terminal ro'yxatdan o'chirildi — belgilari ham.</summary>
    public Task RemoveTerminalMarksAsync(string terminalKey, CancellationToken ct = default) => ResetTerminalMarksAsync(terminalKey, ct);

    /// <summary>Seriya bilingach: manzil kalitidagi belgilar seriya kalitiga.</summary>
    public Task RenameTerminalMarksAsync(string oldKey, string newKey, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (oldKey == newKey)
                return;
            var rows = await db.TerminalEmployees.Where(t => t.TerminalKey == oldKey).ToListAsync(ct);
            if (rows.Count == 0)
                return;
            var existing = await db.TerminalEmployees.Where(t => t.TerminalKey == newKey).Select(t => t.EmployeeId).ToListAsync(ct);
            db.TerminalEmployees.RemoveRange(rows);
            foreach (var r in rows.Where(r => !existing.Contains(r.EmployeeId)))
                db.TerminalEmployees.Add(new TerminalEmployee { TerminalKey = newKey, EmployeeId = r.EmployeeId, WrittenSignature = r.WrittenSignature, FaceWrittenAt = r.FaceWrittenAt, TerminalName = r.TerminalName });
            await db.SaveChangesAsync(ct);
        }, ct);

    // ---------- Bosqich 8 §2: xom tanishlar outbox'i ----------

    /// <summary>Tanishlarni outbox'ga (takror kalit o'tkaziladi) va terminal kursorini oldinga suradi.</summary>
    public Task<int> AddTapsAsync(IReadOnlyList<AgentTap> taps, string cursorKey, long lastSerial, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var added = 0;
            foreach (var t in taps)
                if (await db.Taps.FindAsync([t.TerminalSerial, t.SerialNo, t.OccurredAt], ct) is null)
                {
                    db.Taps.Add(t);
                    added++;
                }
            await db.SaveChangesAsync(ct);
            await UpsertCursorAsync(db, cursorKey, lastSerial, force: false, ct);
            return added;
        }, ct);

    /// <summary>Jo'natilmaganlar (Unknown'lar ham) — vaqt tartibida.</summary>
    public Task<List<AgentTap>> GetUnsentTapsAsync(int limit, CancellationToken ct = default) =>
        RunAsync(db => db.Taps.AsNoTracking().Where(t => t.SentAt == null).OrderBy(t => t.OccurredAt).ThenBy(t => t.SerialNo).Take(limit).ToListAsync(ct), ct);

    /// <summary>Server javobi: Accepted/Duplicate/Skipped — yetkazildi (SentAt); Unknown — outbox'da qoladi, urinish sanaladi.</summary>
    public Task MarkTapsAsync(IEnumerable<(AgentTap Tap, TapOutcome Outcome)> results, DateTimeOffset at, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            foreach (var (tap, outcome) in results)
            {
                var row = await db.Taps.FindAsync([tap.TerminalSerial, tap.SerialNo, tap.OccurredAt], ct);
                if (row is null)
                    continue;
                row.Outcome = outcome;
                row.Attempts++;
                if (outcome != TapOutcome.Unknown && outcome != TapOutcome.Pending)
                    row.SentAt = at;
            }
            await db.SaveChangesAsync(ct);
        }, ct);

    /// <summary>Bugun qabul qilingan tanishlar (tray: «Bugun: N ta voqea»).</summary>
    public Task<int> CountAcceptedTapsSinceAsync(DateTimeOffset since, CancellationToken ct = default) =>
        RunAsync(db => db.Taps.CountAsync(t => t.OccurredAt >= since && t.Outcome == TapOutcome.Accepted, ct), ct);

    /// <summary>Yetkazilgan eski tanishlar tozalanadi; Unknown'lar <paramref name="unknownOlderThan"/> dan eski bo'lsa ham (xodim hech kelmadi).</summary>
    public Task<int> PruneTapsAsync(DateTimeOffset olderThan, DateTimeOffset unknownOlderThan, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var n = await db.Taps.Where(t => t.SentAt != null && t.OccurredAt < olderThan).ExecuteDeleteAsync(ct)
                + await db.Taps.Where(t => t.SentAt == null && t.Outcome == TapOutcome.Unknown && t.OccurredAt < unknownOlderThan).ExecuteDeleteAsync(ct);
            db.ChangeTracker.Clear();
            return n;
        }, ct);

    /// <summary>
    /// Jo'natilmagan tanishlar soni (Pending + Unknown). B4 (G1): boshqa o'rnatmaga o'tishda ular TASHLANMAYDI — yangi o'rnatmaga
    /// yuboriladi (ulanishdan oldingi tabel↔ism tekshiruvi bilan himoyalangan).
    /// </summary>
    public Task<int> CountUnsentTapsAsync(CancellationToken ct = default) =>
        RunAsync(db => db.Taps.CountAsync(t => t.SentAt == null, ct), ct);

    /// <summary>
    /// Bosqich 8 §0.1: boshqa o'rnatmaga ulanganda outbox'dagi JO'NATILMAGAN voqealar (eski o'rnatma xodim Id'lari bilan — yangi
    /// serverda 400 «Noma'lum xodim» bo'lib navbatni tiqib qo'yardi) tashlanadi; jo'natilganlar (almashinuv tarixi) qoladi.
    /// </summary>
    public Task<int> DiscardUnsentEventsAsync(CancellationToken ct = default) =>
        RunAsync(async db => { var n = await db.Events.Where(e => e.SentAt == null).ExecuteDeleteAsync(ct); db.ChangeTracker.Clear(); return n; }, ct);

    // ---------- Voqealar ----------

    public Task<List<AgentEvent>> GetUnsentEventsAsync(int limit, CancellationToken ct = default) =>
        RunAsync(db => db.Events.AsNoTracking().Where(e => e.SentAt == null).OrderBy(e => e.TerminalSerialNo).Take(limit).ToListAsync(ct), ct);

    /// <summary>Har xodimning oxirgi voqeasi (almashinuv uchun) — faqat so'nggi <paramref name="since"/> dan keyingilar.</summary>
    public Task<Dictionary<Guid, AgentEvent>> GetLastEventsAsync(DateTimeOffset since, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var rows = await db.Events.AsNoTracking().Where(e => e.OccurredAt >= since).OrderBy(e => e.OccurredAt).ThenBy(e => e.Type).ToListAsync(ct);
            var result = new Dictionary<Guid, AgentEvent>();
            foreach (var r in rows)
                result[r.EmployeeId] = r;
            return result;
        }, ct);

    /// <summary>Voqealarni outbox'ga (takror Id o'tkaziladi) va terminal kursorini (<paramref name="cursorKey"/>) oldinga suradi.</summary>
    public Task AddEventsAsync(IReadOnlyList<AgentEvent> events, string cursorKey, long lastSerial, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            foreach (var e in events)
                if (await db.Events.FindAsync([e.Id], ct) is null)
                    db.Events.Add(e);
            await db.SaveChangesAsync(ct);
            await UpsertCursorAsync(db, cursorKey, lastSerial, force: false, ct);
        }, ct);

    public Task MarkEventsSentAsync(IEnumerable<Guid> ids, DateTimeOffset at, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var set = ids.ToHashSet();
            if (set.Count == 0)
                return;
            await db.Events.Where(e => set.Contains(e.Id)).ExecuteUpdateAsync(s => s.SetProperty(e => e.SentAt, at), ct);
            db.ChangeTracker.Clear();
        }, ct);

    /// <summary>Shu vaqtdan keyingi voqealar soni (tray: «Bugun: N ta voqea»).</summary>
    public Task<int> CountEventsSinceAsync(DateTimeOffset since, CancellationToken ct = default) =>
        RunAsync(db => db.Events.CountAsync(e => e.OccurredAt >= since, ct), ct);

    /// <summary>Jo'natilgan eski voqealarni tozalaydi (almashinuv uchun oxirgi kunlar yetadi).</summary>
    public Task PruneEventsAsync(DateTimeOffset olderThan, CancellationToken ct = default) =>
        RunAsync(async db => { var n = await db.Events.Where(e => e.SentAt != null && e.OccurredAt < olderThan).ExecuteDeleteAsync(ct); db.ChangeTracker.Clear(); return n; }, ct);

    // ---------- Buyruqlar ----------

    public Task<bool> IsCommandDoneAsync(Guid id, CancellationToken ct = default) =>
        RunAsync(async db => await db.Commands.AnyAsync(c => c.Id == id && c.FinishedAt != null, ct), ct);

    public Task LogCommandAsync(AgentCommandLog entry, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var row = await db.Commands.FindAsync([entry.Id], ct);
            if (row is null)
                db.Commands.Add(entry);
            else
            {
                row.FinishedAt = entry.FinishedAt;
                row.Done = entry.Done;
                row.Error = entry.Error;
                row.ResultBase64 = entry.ResultBase64 ?? row.ResultBase64;
            }
            await db.SaveChangesAsync(ct);
        }, ct);

    public Task<List<AgentCommandLog>> GetCommandLogAsync(int limit, CancellationToken ct = default) =>
        RunAsync(db => db.Commands.AsNoTracking().OrderByDescending(c => c.ReceivedAt).Take(limit).ToListAsync(ct), ct);

    public Task<AgentCommandLog?> GetCommandAsync(Guid id, CancellationToken ct = default) =>
        RunAsync(db => db.Commands.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct), ct);

    /// <summary>§6: oynadan buyruq — navbatga (baza), sikl uyg'onadi (<see cref="StateChanged"/>). Qaytaradi buyruq Id.</summary>
    /// <param name="terminalKey">Qaysi terminalga; null — faol terminal.</param>
    public async Task<Guid> EnqueueLocalCommandAsync(TerminalCommandType type, Guid? employeeId, DateTimeOffset now, CancellationToken ct = default, string? terminalKey = null)
    {
        var id = Guid.NewGuid();
        await RunAsync(async db =>
        {
            db.Commands.Add(new AgentCommandLog { Id = id, Type = type, EmployeeId = employeeId, ReceivedAt = now, Local = true, TerminalKey = terminalKey });
            await db.SaveChangesAsync(ct);
        }, ct);
        StateChanged?.Invoke();
        return id;
    }

    /// <summary>Hali bajarilmagan lokal buyruqlar (tartibda).</summary>
    public Task<List<AgentCommandLog>> GetPendingLocalCommandsAsync(CancellationToken ct = default) =>
        RunAsync(db => db.Commands.AsNoTracking().Where(c => c.Local && c.FinishedAt == null).OrderBy(c => c.ReceivedAt).ToListAsync(ct), ct);

    private static AgentState Clone(AgentState s) => s.Clone();

    /// <summary>Keyin qo'shilgan ustunlar (jadval, nom, DDL) — eski bazada ALTER TABLE bilan qo'shiladi (EnsureCreated mavjud bazani o'zgartirmaydi).</summary>
    private static readonly (string Table, string Column, string Ddl)[] ColumnsAdded =
    [
        ("State", "ServerId", "ALTER TABLE \"State\" ADD COLUMN \"ServerId\" TEXT NULL;"),
        ("State", "InitialLookBackDays", "ALTER TABLE \"State\" ADD COLUMN \"InitialLookBackDays\" INTEGER NOT NULL DEFAULT 30;"),
        ("State", "ImportConfirmed", "ALTER TABLE \"State\" ADD COLUMN \"ImportConfirmed\" INTEGER NOT NULL DEFAULT 0;"),
        ("Events", "TerminalSerial", "ALTER TABLE \"Events\" ADD COLUMN \"TerminalSerial\" TEXT NULL;"),
        ("Commands", "Local", "ALTER TABLE \"Commands\" ADD COLUMN \"Local\" INTEGER NOT NULL DEFAULT 0;"),
        ("Commands", "ResultBase64", "ALTER TABLE \"Commands\" ADD COLUMN \"ResultBase64\" TEXT NULL;"),
        ("Commands", "TerminalKey", "ALTER TABLE \"Commands\" ADD COLUMN \"TerminalKey\" TEXT NULL;"),
        ("TerminalCursors", "Epoch", "ALTER TABLE \"TerminalCursors\" ADD COLUMN \"Epoch\" INTEGER NOT NULL DEFAULT 0;"),
        ("TerminalCursors", "PolledAt", "ALTER TABLE \"TerminalCursors\" ADD COLUMN \"PolledAt\" INTEGER NULL;"),
        ("TerminalEmployees", "TerminalName", "ALTER TABLE \"TerminalEmployees\" ADD COLUMN \"TerminalName\" TEXT NULL;"),
    ];

    /// <summary>Keyin qo'shilgan jadvallar — eski bazada CREATE TABLE IF NOT EXISTS (EF modeli bilan bir xil ustunlar).</summary>
    private static readonly string[] TablesAdded =
    [
        "CREATE TABLE IF NOT EXISTS \"TerminalCursors\" (\"Key\" TEXT NOT NULL CONSTRAINT \"PK_TerminalCursors\" PRIMARY KEY, \"LastSerialNo\" INTEGER NOT NULL, \"UpdatedAt\" INTEGER NULL);",
        "CREATE TABLE IF NOT EXISTS \"TerminalEmployees\" (\"TerminalKey\" TEXT NOT NULL, \"EmployeeId\" TEXT NOT NULL, \"WrittenSignature\" TEXT NULL, \"FaceWrittenAt\" INTEGER NULL, CONSTRAINT \"PK_TerminalEmployees\" PRIMARY KEY (\"TerminalKey\", \"EmployeeId\"));",
        "CREATE TABLE IF NOT EXISTS \"Taps\" (\"TerminalSerial\" TEXT NOT NULL, \"SerialNo\" INTEGER NOT NULL, \"OccurredAt\" INTEGER NOT NULL, \"EmployeeNo\" TEXT NOT NULL, \"ButtonStatus\" TEXT NULL, \"FaceOk\" INTEGER NOT NULL, \"CreatedAt\" INTEGER NOT NULL, \"SentAt\" INTEGER NULL, \"Outcome\" INTEGER NOT NULL, \"Attempts\" INTEGER NOT NULL, CONSTRAINT \"PK_Taps\" PRIMARY KEY (\"TerminalSerial\", \"SerialNo\", \"OccurredAt\"));",
        "CREATE INDEX IF NOT EXISTS \"IX_Taps_SentAt\" ON \"Taps\" (\"SentAt\");",
    ];

    /// <summary>agent.db migratsiyasiz: yangi ustun/jadvallar yo'q bo'lsa qo'shiladi (eski baza o'qilaveradi, kesh saqlanadi).</summary>
    private static async Task EnsureSchemaAdditionsAsync(AgentDbContext db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        foreach (var ddl in TablesAdded)
            await db.Database.ExecuteSqlRawAsync(ddl, ct);
        var existing = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in ColumnsAdded.Select(c => c.Table).Distinct())
        {
            var set = existing[table] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                set.Add(reader.GetString(1));
        }
        foreach (var (table, column, ddl) in ColumnsAdded)
            if (!existing[table].Contains(column))
                await db.Database.ExecuteSqlRawAsync(ddl, ct);
    }

    public void Dispose()
    {
        ConfigFile.Dispose();
        _db?.Dispose();
        _db = null;
        _gate.Dispose();
    }
}
