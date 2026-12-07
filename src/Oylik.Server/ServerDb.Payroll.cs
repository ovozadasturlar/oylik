using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server;

// ---------- Bosqich 7 (B1): server-markaziy oylik — hamma ma'lumot shu yerda (docs/reja-server-markaz.md, docs/api-v2.md) ----------
// Oylik.Core domen turlari (PayrollPeriod, PayrollLine, Advance, Employee, WorkSchedule, ...) to'g'ridan-to'g'ri saqlanadi —
// TZ §4 qoidalari serverda o'sha kod bilan bajariladi. Har jadvalda soya ustun InstallationId; kalit (InstallationId, Id) —
// desktopdagi doimiy namuna Id'lari (1-tarmoq, Kunduzgi jadval) har o'rnatmada bir xil bo'lishi mumkin (import-legacy Id saqlaydi).
// RowVersion: PostgreSQL — tizim ustuni xmin (xid); SQLite (testlar) — oddiy ustun, SaveChanges'da oshiriladi.

/// <summary>O'rnatma sozlamalari (TZ 5.6, hisob siyosati H5–H7) — bitta qator; ko'rinish (til, mavzu) desktopda lokal.</summary>
public sealed class InstallationSettings
{
    public Guid InstallationId { get; set; }
    public string CompanyName { get; set; } = "";
    public int DaysInMonth { get; set; } = 30;
    public int HoursPerDay { get; set; } = 8;
    public bool ShortInputEnabled { get; set; } = true;
    public int LateGraceMinutes { get; set; } = 5;
    public int AbsentAfterMinutes { get; set; } = 60;
    public int GreenPercent { get; set; } = 95;
    public int YellowPercent { get; set; } = 75;
    public Domain.OvertimePolicy OvertimePolicy { get; set; } = Domain.OvertimePolicy.None;
    public decimal OvertimeValue { get; set; } = 1m;
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Foydalanuvchi hisobi (docs/api-v2.md §2). Login o'rnatma ichida yagona (katta-kichik harf farqsiz).</summary>
public sealed class UserAccount
{
    public Guid Id { get; set; }
    public Guid InstallationId { get; set; }
    public string Login { get; set; } = "";
    /// <summary>Qidiruv uchun: <see cref="Login"/> kichik harfda.</summary>
    public string LoginKey { get; set; } = "";
    public string Name { get; set; } = "";
    public Contracts.V2.UserRole Role { get; set; }
    /// <summary>PBKDF2 xeshi (tuz bilan) — ochiq parol saqlanmaydi.</summary>
    public string PasswordHash { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PasswordChangedAt { get; set; }
}

/// <summary>Sessiya: token faqat SHA-256 xeshi; 12 soat, ishlatilganda uzayadi; Admin bekor qiladi.</summary>
public sealed class UserSession
{
    public Guid Id { get; set; }
    public Guid InstallationId { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = "";
    /// <summary>Qaysi kompyuter (o'rnatma kaliti) orqali.</summary>
    public Guid? ApiKeyId { get; set; }
    public string? DeviceName { get; set; }
    public string? IpAddress { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>
/// B4 (3a): bajarilgan Excel/API import (<c>ImportRequest.RequestId</c>) — import bilan bitta SaveChanges'da yoziladi. Takror so'rov
/// (xesh bir xil) avvalgi javobni oladi, qayta bajarilmaydi; boshqa mazmun → 409 ID_CONFLICT. <see cref="RetentionDays"/> kundan eskisi o'chiriladi.
/// </summary>
public sealed class ImportRequestRecord
{
    public const int RetentionDays = 30;

    public Guid InstallationId { get; set; }
    public Guid RequestId { get; set; }
    /// <summary>SHA-256 (hex) — <c>RequestId</c>siz so'rov JSON'i.</summary>
    public string RequestHash { get; set; } = "";
    public string ResponseJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Audit (TZ 5.9): kim (hisob), qayerdan (kompyuter, IP), nima (jadval/yozuv/maydon), eski → yangi.</summary>
public sealed class AuditRecord
{
    /// <summary>Ustun chegaralari — baza konfiguratsiyasi, <c>V2Audit</c> va import-legacy kesishi shulardan.</summary>
    public const int EntityMaxLength = 40, FieldMaxLength = 60, ValueMaxLength = 500;

    public long Id { get; set; }
    public Guid InstallationId { get; set; }
    public DateTimeOffset At { get; set; }
    public Guid? UserId { get; set; }
    public string? UserLogin { get; set; }
    public string? Machine { get; set; }
    public string? IpAddress { get; set; }
    public string Entity { get; set; } = "";
    public Guid EntityId { get; set; }
    /// <summary>Xodimga oid yozuvlarda — filtr (audit?employeeId=).</summary>
    public Guid? EmployeeId { get; set; }
    public Guid? PeriodId { get; set; }
    public string Field { get; set; } = "";
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string? Comment { get; set; }
}

public sealed partial class ServerDb
{
    /// <summary>Soya ustunlar nomlari.</summary>
    public const string InstallationColumn = "InstallationId";
    public const string RowVersionProperty = "RowVersion";

    public DbSet<Domain.Employee> Staff => Set<Domain.Employee>();
    public DbSet<Domain.PayrollPeriod> Periods => Set<Domain.PayrollPeriod>();
    public DbSet<Domain.PayrollLine> Lines => Set<Domain.PayrollLine>();
    public DbSet<Domain.Advance> Advances => Set<Domain.Advance>();
    public DbSet<Domain.Branch> Branches => Set<Domain.Branch>();
    public DbSet<Domain.WorkSchedule> Schedules => Set<Domain.WorkSchedule>();
    public DbSet<Domain.EmployeeScheduleAssignment> ScheduleAssignments => Set<Domain.EmployeeScheduleAssignment>();
    public DbSet<Domain.ScheduleOverride> ScheduleOverrides => Set<Domain.ScheduleOverride>();
    public DbSet<Domain.ExcusedDay> ExcusedDays => Set<Domain.ExcusedDay>();
    public DbSet<InstallationSettings> Settings => Set<InstallationSettings>();
    public DbSet<UserAccount> Users => Set<UserAccount>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<AuditRecord> AuditLog => Set<AuditRecord>();
    public DbSet<ImportRequestRecord> ImportRequests => Set<ImportRequestRecord>();

    /// <summary>Yozuvning o'rnatmasi (soya ustun) — yangi domen obyektini qo'shishdan oldin beriladi.</summary>
    public void SetInstallation(object entity, Guid installationId) =>
        Entry(entity).Property(InstallationColumn).CurrentValue = installationId;

    /// <summary>
    /// Yozuv versiyasi (409 ROW_CONFLICT uchun) — API'da matn. Soya ustun: yozuv kuzatilayotgan bo'lishi shart
    /// (AsNoTracking bilan o'qilgan obyektda qiymat yo'q — xato beradi, jim «0» emas).
    /// </summary>
    public string RowVersionOf(object entity)
    {
        var entry = Entry(entity);
        if (entry.State == EntityState.Detached)
            throw new InvalidOperationException($"{entity.GetType().Name}: RowVersion faqat kuzatilayotgan yozuvda (AsNoTracking emas).");
        return Convert.ToString(entry.Property(RowVersionProperty).CurrentValue, System.Globalization.CultureInfo.InvariantCulture) ?? "0";
    }

    /// <summary>Klient yuborgan versiyani asl qiymat qilib qo'yadi — SaveChanges eskisini topsa DbUpdateConcurrencyException.</summary>
    public bool ExpectRowVersion(object entity, string rowVersion)
    {
        if (!uint.TryParse(rowVersion, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var expected))
            return false;
        Entry(entity).Property(RowVersionProperty).OriginalValue = expected;
        return true;
    }

    private bool IsPostgres => Database.IsNpgsql();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        BumpRowVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        BumpRowVersions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
    }

    /// <summary>SQLite: xmin yo'q — versiya qo'lda oshiriladi (PostgreSQL'da server o'zi beradi).</summary>
    private void BumpRowVersions()
    {
        if (IsPostgres)
            return;
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
                continue;
            if (entry.Metadata.FindProperty(RowVersionProperty) is null)
                continue;
            var version = entry.Property(RowVersionProperty);
            version.CurrentValue = unchecked((uint)(version.OriginalValue ?? 0u) + 1u);
        }
    }

    private void ConfigurePayroll(ModelBuilder b)
    {
        var postgres = IsPostgres;

        void Common<T>(EntityTypeBuilder<T> e, string table) where T : class
        {
            e.ToTable(table);
            e.Property<Guid>(InstallationColumn);
            RowVersion(e);
        }

        void RowVersion<T>(EntityTypeBuilder<T> e) where T : class
        {
            var v = e.Property<uint>(RowVersionProperty).IsConcurrencyToken();
            if (postgres)
                v.HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate();
        }

        // Pul va kun aniq: bigint, numeric(5,2); vaqt — timestamptz (PostgreSQL), UTC'ga keltiriladi.
        void Times<T>(EntityTypeBuilder<T> e) where T : class
        {
            if (!postgres)
                return; // SQLite: konvensiya — UTC ticks
            foreach (var p in typeof(T).GetProperties().Where(p => p.PropertyType == typeof(DateTimeOffset) || p.PropertyType == typeof(DateTimeOffset?)))
            {
                var property = e.Property(p.Name).HasColumnType("timestamp with time zone");
                property.HasConversion(p.PropertyType == typeof(DateTimeOffset) ? UtcConverter : NullableUtcConverter);
            }
        }

        b.Entity<Domain.Employee>(e =>
        {
            Common(e, "Staff");
            Times(e);
            e.HasKey(InstallationColumn, nameof(Domain.Employee.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.FullName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Note).HasMaxLength(100);
            e.Property(x => x.OvertimeValue).HasPrecision(18, 2);
            e.Ignore(x => x.SyncHash); // desktop sinxroni (v1) — serverda kerak emas
            e.HasIndex(InstallationColumn, nameof(Domain.Employee.TabelNo));
            e.HasIndex(InstallationColumn, nameof(Domain.Employee.FullName));
        });

        b.Entity<Domain.PayrollPeriod>(e =>
        {
            Common(e, "Periods");
            Times(e);
            e.HasKey(InstallationColumn, nameof(Domain.PayrollPeriod.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Ignore(x => x.Key);
            e.HasIndex(InstallationColumn, nameof(Domain.PayrollPeriod.Year), nameof(Domain.PayrollPeriod.Month)).IsUnique();
            e.HasMany(x => x.Lines).WithOne()
                .HasForeignKey(InstallationColumn, nameof(Domain.PayrollLine.PeriodId))
                .HasPrincipalKey(InstallationColumn, nameof(Domain.PayrollPeriod.Id))
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Domain.PayrollLine>(e =>
        {
            Common(e, "Lines");
            e.HasKey(InstallationColumn, nameof(Domain.PayrollLine.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.DaysWorked).HasPrecision(5, 2);
            e.Property(x => x.OvertimeValue).HasPrecision(18, 2);
            e.Ignore(x => x.IsSchedule);
            e.Ignore(x => x.HourlyRate);
            e.HasIndex(InstallationColumn, nameof(Domain.PayrollLine.PeriodId), nameof(Domain.PayrollLine.EmployeeId)).IsUnique();
            e.HasIndex(InstallationColumn, nameof(Domain.PayrollLine.EmployeeId));
            e.HasOne(x => x.Employee).WithMany()
                .HasForeignKey(InstallationColumn, nameof(Domain.PayrollLine.EmployeeId))
                .HasPrincipalKey(InstallationColumn, nameof(Domain.Employee.Id))
                .OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Advances).WithOne()
                .HasForeignKey(InstallationColumn, nameof(Domain.Advance.PayrollLineId))
                .HasPrincipalKey(InstallationColumn, nameof(Domain.PayrollLine.Id))
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Domain.Advance>(e =>
        {
            Common(e, "Advances");
            Times(e);
            e.HasKey(InstallationColumn, nameof(Domain.Advance.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Note).HasMaxLength(200);
            e.HasIndex(InstallationColumn, nameof(Domain.Advance.SourcePeriodId));
        });

        // 3.9: tarmoq ishlatilayotgani kod darajasida tekshiriladi — FK yo'q (desktop kabi).
        b.Entity<Domain.Branch>(e =>
        {
            Common(e, "Branches");
            e.HasKey(InstallationColumn, nameof(Domain.Branch.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
        });

        b.Entity<Domain.WorkSchedule>(e =>
        {
            Common(e, "Schedules");
            e.HasKey(InstallationColumn, nameof(Domain.WorkSchedule.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
        });

        b.Entity<Domain.EmployeeScheduleAssignment>(e =>
        {
            Common(e, "ScheduleAssignments");
            Times(e);
            e.HasKey(InstallationColumn, nameof(Domain.EmployeeScheduleAssignment.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(InstallationColumn, nameof(Domain.EmployeeScheduleAssignment.EmployeeId), nameof(Domain.EmployeeScheduleAssignment.EffectiveFrom));
        });

        b.Entity<Domain.ScheduleOverride>(e =>
        {
            Common(e, "ScheduleOverrides");
            Times(e);
            e.HasKey(InstallationColumn, nameof(Domain.ScheduleOverride.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Note).HasMaxLength(200);
            e.HasIndex(InstallationColumn, nameof(Domain.ScheduleOverride.EmployeeId), nameof(Domain.ScheduleOverride.Date));
        });

        b.Entity<Domain.ExcusedDay>(e =>
        {
            Common(e, "ExcusedDays");
            Times(e);
            e.HasKey(InstallationColumn, nameof(Domain.ExcusedDay.Id));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Note).HasMaxLength(200);
            e.HasIndex(InstallationColumn, nameof(Domain.ExcusedDay.EmployeeId), nameof(Domain.ExcusedDay.Date));
        });

        b.Entity<InstallationSettings>(e =>
        {
            e.ToTable("InstallationSettings");
            RowVersion(e);
            Times(e);
            e.HasKey(x => x.InstallationId);
            e.Property(x => x.CompanyName).HasMaxLength(200);
            e.Property(x => x.OvertimeValue).HasPrecision(18, 2);
        });

        b.Entity<UserAccount>(e =>
        {
            RowVersion(e);
            Times(e);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Login).HasMaxLength(50).IsRequired();
            e.Property(x => x.LoginKey).HasMaxLength(50).IsRequired();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Role).HasConversion<int>();
            e.Property(x => x.PasswordHash).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.InstallationId, x.LoginKey }).IsUnique();
        });

        b.Entity<UserSession>(e =>
        {
            Times(e);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.InstallationId, x.UserId });
            e.Property(x => x.DeviceName).HasMaxLength(100);
            e.Property(x => x.IpAddress).HasMaxLength(64);
        });

        b.Entity<AuditRecord>(e =>
        {
            e.ToTable("AuditLog");
            Times(e);
            e.Property(x => x.UserLogin).HasMaxLength(50);
            e.Property(x => x.Machine).HasMaxLength(200);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.Entity).HasMaxLength(AuditRecord.EntityMaxLength).IsRequired();
            e.Property(x => x.Field).HasMaxLength(AuditRecord.FieldMaxLength).IsRequired();
            e.Property(x => x.OldValue).HasMaxLength(AuditRecord.ValueMaxLength);
            e.Property(x => x.NewValue).HasMaxLength(AuditRecord.ValueMaxLength);
            e.Property(x => x.Comment).HasMaxLength(AuditRecord.ValueMaxLength);
            e.HasIndex(x => new { x.InstallationId, x.At });
            e.HasIndex(x => new { x.InstallationId, x.EmployeeId, x.At });
            e.HasIndex(x => new { x.InstallationId, x.EntityId });
        });

        b.Entity<ImportRequestRecord>(e =>
        {
            e.ToTable("ImportRequests");
            Times(e);
            e.HasKey(x => new { x.InstallationId, x.RequestId });
            e.Property(x => x.RequestHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.ResponseJson).IsRequired();
            e.HasIndex(x => new { x.InstallationId, x.CreatedAt });
        });
    }

    /// <summary>Npgsql timestamptz faqat UTC (offset 0) qabul qiladi.</summary>
    private static readonly ValueConverter<DateTimeOffset, DateTimeOffset> UtcConverter =
        new(v => v.ToUniversalTime(), v => v);

    private static readonly ValueConverter<DateTimeOffset?, DateTimeOffset?> NullableUtcConverter =
        new(v => v.HasValue ? v.Value.ToUniversalTime() : v, v => v);
}
