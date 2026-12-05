using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Oylik.Contracts;

namespace Oylik.Data.Agent;

// Bosqich 5 (zanjir, reja-zanjir.md 6.2): agentning O'Z bazasi — `OYLIK_HOME\agent.db`. Desktop bazasi (oylik.db) va
// PayrollService ishlatilmaydi. Bu kesh: yo'qolsa serverdan tiklanadi (faqat sozlamalar qayta kiritiladi).
// Pul ma'lumoti yo'q. Sirlar (API kalit, terminal paroli) DPAPI bilan shifrlangan (SecretProtector).

/// <summary>Bitta qator (Id=1): sozlamalar + kursorlar.</summary>
public sealed class AgentState
{
    /// <summary>
    /// 2 — 6.1: <see cref="ServerId"/> ustuni; 3 — Bosqich 8 §0: <see cref="InitialLookBackDays"/>, <see cref="ImportConfirmed"/>
    /// (hammasi ALTER TABLE bilan qo'shiladi, kesh va kursorlar tozalanmaydi).
    /// </summary>
    public const int CurrentSchemaVersion = 3;

    /// <summary>«Dastlabki import: N kun» standart qiymati va chegarasi (Sozlamalar → Terminal).</summary>
    public const int DefaultInitialLookBackDays = 30;
    public const int MaxInitialLookBackDays = 90;

    public int Id { get; set; } = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    // Server (JOIN, Kind=Agent)
    public string? LocalServerUrl { get; set; }
    public string? ServerUrl { get; set; }
    /// <summary>Agent API kaliti — DPAPI (CurrentUser).</summary>
    public string? ApiKey { get; set; }
    public Guid? InstallationId { get; set; }
    public int TabelBase { get; set; }
    /// <summary>Serverdagi agent Id (ApiKey Id) — PUT status javobidan; buyruq TargetAgentId shu bilan solishtiriladi.</summary>
    public Guid? AgentId { get; set; }
    /// <summary>6.1: eslab qolingan server kimligi (health <c>serverId</c>) — birinchi muvaffaqiyatli ulanishda; boshqa ID'li manzilga kalit yuborilmaydi.</summary>
    public Guid? ServerId { get; set; }
    public bool RealtimeEnabled { get; set; } = true;
    public int PollingIntervalSeconds { get; set; } = 30;

    // Terminal
    public string? TerminalUrl { get; set; }
    /// <summary>Admin paroli — DPAPI.</summary>
    public string? TerminalPassword { get; set; }
    public bool TerminalEnabled { get; set; }
    public bool TerminalRequireConfirm { get; set; }
    public string? TerminalSerial { get; set; }
    /// <summary>Terminaldan o'qilgan oxirgi voqea SerialNo (kursor).</summary>
    public long TerminalLastSerial { get; set; }
    /// <summary>
    /// Bosqich 8 §0.3: kursor 0 bo'lgan birinchi pollda terminal tarixidan shuncha kun orqaga import (0–90, standart 30);
    /// 0 — hech narsa import qilinmaydi, kursor terminalning joriy oxirgi SerialNo'siga qo'yiladi (faqat hozirdan).
    /// </summary>
    public int InitialLookBackDays { get; set; } = DefaultInitialLookBackDays;
    /// <summary>
    /// Bosqich 8 §0.2: serverdan xodimlar 0 bo'lsa («Kompyuter ID to'g'rimi?») terminaldan xodim/voqea importi foydalanuvchi
    /// Sozlamalarda «Davom et» bosmaguncha boshlanmaydi — bosilgach true; boshqa o'rnatmaga ulanishda qaytadan false.
    /// </summary>
    public bool ImportConfirmed { get; set; }

    // Kursorlar / vaqtlar
    /// <summary>Xodimlar pull kursori (server UpdatedAt, shu jumladan).</summary>
    public DateTimeOffset? EmployeesSyncedAt { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public DateTimeOffset? LastStatusReportAt { get; set; }

    /// <summary>UI tili (tray/sozlamalar oynasi): "uz-Latn" / "uz-Cyrl" / "ru".</summary>
    public string Language { get; set; } = "uz-Latn";

    public bool ServerConfigured => (LocalServerUrl is { Length: > 0 } || ServerUrl is { Length: > 0 }) && ApiKey is { Length: > 0 };
    public bool TerminalConfigured => TerminalUrl is { Length: > 0 } && TerminalPassword is { Length: > 0 };

    /// <summary>O'zgarmas nusxa (ko'rsatish uchun).</summary>
    public AgentState Clone() => (AgentState)MemberwiseClone();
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
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>null — hali serverga yetmagan.</summary>
    public DateTimeOffset? SentAt { get; set; }
}

/// <summary>Bajarilgan/bajarilayotgan buyruqlar jurnali (diagnostika; takror bajarilmasin).</summary>
public sealed class AgentCommandLog
{
    public Guid Id { get; set; }
    public TerminalCommandType Type { get; set; }
    public Guid? EmployeeId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public bool Done { get; set; }
    public string? Error { get; set; }
}

public sealed class AgentDbContext(DbContextOptions<AgentDbContext> options) : DbContext(options)
{
    public DbSet<AgentState> State => Set<AgentState>();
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
            e.Ignore(x => x.ServerConfigured);
            e.Ignore(x => x.TerminalConfigured);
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
/// agent.db ustidagi barcha amallar — bitta DbContext, ketma-ket (semafor): agent sikli (fon oqimi) va «Sozlamalar»
/// oynasi (UI oqimi) bitta nusxani ulashadi. <see cref="StateChanged"/> — sozlama saqlandi (sikl darhol uyg'onadi).
/// </summary>
public sealed class AgentStore : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private AgentDbContext? _db;
    private AgentState _state = new();

    public AgentStore(AppPaths paths) : this(PathOf(paths)) { }

    public AgentStore(string dbPath) => _path = dbPath;

    public static string PathOf(AppPaths paths) => Path.Combine(paths.Root, "agent.db");

    public string DbPath => _path;

    public bool IsOpen => _db is not null;

    /// <summary>Oxirgi o'qilgan/saqlangan holat (o'zgarmas nusxa: ko'rsatish uchun; o'zgartirish — <see cref="UpdateStateAsync"/>).</summary>
    public AgentState State => Volatile.Read(ref _state);

    /// <summary>Sozlama/kursor saqlandi (qaysi oqimdan bo'lsa ham) — sikl uyg'onadi.</summary>
    public event Action? StateChanged;

    /// <summary>Bazani ochadi/yaratadi (EnsureCreated, WAL). Sxema versiyasi eski bo'lsa kesh jadvallari qayta yaratiladi, sozlamalar saqlanadi.</summary>
    public async Task OpenAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var db = new AgentDbContext(AgentDbContext.CreateOptions(_path));
            await db.Database.EnsureCreatedAsync(ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
            await AddMissingColumnsAsync(db, ct);
            var state = await db.State.FirstOrDefaultAsync(ct);
            if (state is null)
            {
                state = new AgentState();
                db.State.Add(state);
                await db.SaveChangesAsync(ct);
            }
            else if (state.SchemaVersion is 1 or 2)
            {
                // 1 → 2 → 3: faqat sozlama ustunlari qo'shildi (yuqorida, standart qiymat bilan) — kesh va kursorlar qoladi.
                state.SchemaVersion = AgentState.CurrentSchemaVersion;
                await db.SaveChangesAsync(ct);
            }
            else if (state.SchemaVersion != AgentState.CurrentSchemaVersion)
            {
                // Kesh jadvallari eski sxemada — tozalab qayta yaratamiz; sozlamalar (kalit, terminal) qoladi, kursorlar boshidan.
                var keep = Clone(state);
                await db.DisposeAsync();
                SqliteConnection.ClearAllPools();
                File.Delete(_path);
                db = new AgentDbContext(AgentDbContext.CreateOptions(_path));
                await db.Database.EnsureCreatedAsync(ct);
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
                keep.SchemaVersion = AgentState.CurrentSchemaVersion;
                keep.EmployeesSyncedAt = null;
                keep.TerminalLastSerial = 0;
                db.State.Add(keep);
                await db.SaveChangesAsync(ct);
                state = keep;
            }
            _db?.Dispose();
            _db = db;
            Volatile.Write(ref _state, Clone(state));
        }
        finally
        {
            _gate.Release();
        }
    }

    private AgentDbContext Db => _db ?? throw new InvalidOperationException("AgentStore ochilmagan (OpenAsync).");

    /// <summary>Holatni o'zgartirib saqlaydi; <see cref="StateChanged"/> chaqiriladi.</summary>
    public async Task UpdateStateAsync(Action<AgentState> change, CancellationToken ct = default)
    {
        await RunAsync(async db =>
        {
            var row = await db.State.SingleAsync(ct);
            change(row);
            await db.SaveChangesAsync(ct);
            Volatile.Write(ref _state, Clone(row));
        }, ct);
        StateChanged?.Invoke();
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
        }, ct);

    /// <summary>
    /// Bosqich 8 §0.1: boshqa o'rnatmaga ulanganda xodim keshi (yozuv/yuz belgilari bilan) butunlay tozalanadi — eski o'rnatma
    /// xodimlari «takroriy tabel» bo'lib qolmasin. Voqealar va terminal kursori tegilmaydi. Qaytaradi: o'chirilgan qatorlar.
    /// </summary>
    public Task<int> ClearEmployeesAsync(CancellationToken ct = default) =>
        RunAsync(db => db.Employees.ExecuteDeleteAsync(ct), ct);

    /// <summary>
    /// Bosqich 8 §0.1: boshqa o'rnatmaga ulanganda outbox'dagi JO'NATILMAGAN voqealar (eski o'rnatma xodim Id'lari bilan — yangi
    /// serverda 400 «Noma'lum xodim» bo'lib navbatni tiqib qo'yardi) tashlanadi; jo'natilganlar (almashinuv tarixi) qoladi.
    /// </summary>
    public Task<int> DiscardUnsentEventsAsync(CancellationToken ct = default) =>
        RunAsync(db => db.Events.Where(e => e.SentAt == null).ExecuteDeleteAsync(ct), ct);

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

    public Task AddEventsAsync(IReadOnlyList<AgentEvent> events, long lastSerial, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            foreach (var e in events)
                if (await db.Events.FindAsync([e.Id], ct) is null)
                    db.Events.Add(e);
            var row = await db.State.SingleAsync(ct);
            if (lastSerial > row.TerminalLastSerial)
                row.TerminalLastSerial = lastSerial;
            await db.SaveChangesAsync(ct);
            Volatile.Write(ref _state, Clone(row));
        }, ct);

    public Task MarkEventsSentAsync(IEnumerable<Guid> ids, DateTimeOffset at, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var set = ids.ToHashSet();
            if (set.Count == 0)
                return;
            await db.Events.Where(e => set.Contains(e.Id)).ExecuteUpdateAsync(s => s.SetProperty(e => e.SentAt, at), ct);
        }, ct);

    /// <summary>Shu vaqtdan keyingi voqealar soni (tray: «Bugun: N ta voqea»).</summary>
    public Task<int> CountEventsSinceAsync(DateTimeOffset since, CancellationToken ct = default) =>
        RunAsync(db => db.Events.CountAsync(e => e.OccurredAt >= since, ct), ct);

    /// <summary>Jo'natilgan eski voqealarni tozalaydi (almashinuv uchun oxirgi kunlar yetadi).</summary>
    public Task PruneEventsAsync(DateTimeOffset olderThan, CancellationToken ct = default) =>
        RunAsync(db => db.Events.Where(e => e.SentAt != null && e.OccurredAt < olderThan).ExecuteDeleteAsync(ct), ct);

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
            }
            await db.SaveChangesAsync(ct);
        }, ct);

    public Task<List<AgentCommandLog>> GetCommandLogAsync(int limit, CancellationToken ct = default) =>
        RunAsync(db => db.Commands.AsNoTracking().OrderByDescending(c => c.ReceivedAt).Take(limit).ToListAsync(ct), ct);

    private static AgentState Clone(AgentState s) => s.Clone();

    /// <summary>Sozlama jadvaliga keyin qo'shilgan ustunlar (nom, DDL) — eski bazada ALTER TABLE bilan qo'shiladi.</summary>
    private static readonly (string Name, string Ddl)[] StateColumnsAdded =
    [
        ("ServerId", "ALTER TABLE \"State\" ADD COLUMN \"ServerId\" TEXT NULL;"),
        ("InitialLookBackDays", "ALTER TABLE \"State\" ADD COLUMN \"InitialLookBackDays\" INTEGER NOT NULL DEFAULT 30;"),
        ("ImportConfirmed", "ALTER TABLE \"State\" ADD COLUMN \"ImportConfirmed\" INTEGER NOT NULL DEFAULT 0;"),
    ];

    /// <summary>agent.db migratsiyasiz: yangi sozlama ustunlari yo'q bo'lsa qo'shiladi (eski baza o'qilaveradi, kesh saqlanadi).</summary>
    private static async Task AddMissingColumnsAsync(AgentDbContext db, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(\"State\");";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                existing.Add(reader.GetString(1));
        }
        foreach (var (name, ddl) in StateColumnsAdded)
            if (!existing.Contains(name))
                await db.Database.ExecuteSqlRawAsync(ddl, ct);
    }

    public void Dispose()
    {
        _db?.Dispose();
        _db = null;
        _gate.Dispose();
    }
}
