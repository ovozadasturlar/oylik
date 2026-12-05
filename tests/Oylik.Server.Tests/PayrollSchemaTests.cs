using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.Tests;

/// <summary>
/// B1.1: server-markaziy oylik sxemasi (Core domen turlari + soya InstallationId + RowVersion). Bir xil ssenariy SQLite'da
/// (har doim) va PostgreSQL'da (<c>OYLIK_TEST_PG</c> bo'lsa: migratsiya, xmin, timestamptz).
/// </summary>
public abstract class PayrollSchemaScenarios
{
    protected static readonly Guid A = Guid.NewGuid();
    protected static readonly Guid B = Guid.NewGuid();

    protected abstract ServerDb Open();

    protected async Task Seed_and_scope_by_installation_and_detect_conflicts()
    {
        // Ikki o'rnatmada bir xil namuna Id'lari (desktopdagi doimiy «1-tarmoq», «Kunduzgi») — kalit (InstallationId, Id).
        var employeeId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        foreach (var installation in new[] { A, B })
        {
            await using var db = Open();
            var branch = new Domain.Branch { Id = Domain.Branch.DefaultFirstId, Name = "1-tarmoq", SortOrder = 1 };
            var schedule = new Domain.WorkSchedule { Id = Domain.WorkSchedule.SampleDaytimeId, Name = "Kunduzgi 08:00–17:00", WeekDays = Domain.WorkSchedule.MondayToSaturday };
            var employee = new Domain.Employee { Id = employeeId, FullName = "Олим ака", MonthlySalary = 6_000_000, DailyRate = 200_000, TabelNo = 1, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            var period = new Domain.PayrollPeriod { Id = periodId, Year = 2026, Month = 10 };
            var line = new Domain.PayrollLine { PeriodId = periodId, EmployeeId = employeeId, MonthlySalary = 6_000_000, DailyRate = 200_000, DaysWorked = 22.5m };
            line.Advances.Add(new Domain.Advance { PayrollLineId = line.Id, Date = new DateOnly(2026, 10, 5), Amount = 500_000, CreatedAt = new DateTimeOffset(2026, 10, 5, 9, 0, 0, TimeSpan.FromHours(5)) });
            period.Lines.Add(line);
            foreach (var entity in new object[] { branch, schedule, employee, period, line, line.Advances[0] })
            {
                db.Add(entity);
                db.SetInstallation(entity, installation);
            }
            db.Settings.Add(new InstallationSettings { InstallationId = installation, CompanyName = "Korxona", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = Open())
        {
            var periods = await db.Periods.Where(p => EF.Property<Guid>(p, ServerDb.InstallationColumn) == A)
                .Include(p => p.Lines).ThenInclude(l => l.Advances).Include(p => p.Lines).ThenInclude(l => l.Employee)
                .ToListAsync();
            var line = periods.Should().ContainSingle().Which.Lines.Should().ContainSingle().Subject;
            line.Employee!.FullName.Should().Be("Олим ака");
            line.DaysWorked.Should().Be(22.5m);
            line.Total.Should().Be(4_500_000, "R: kun × kunlik");
            line.Advances.Should().ContainSingle().Which.CreatedAt.Should().Be(new DateTimeOffset(2026, 10, 5, 4, 0, 0, TimeSpan.Zero));
            line.Remainder.Should().Be(4_000_000);
            (await db.Branches.CountAsync()).Should().Be(2, "bir xil Id ikki o'rnatmada");
            (await db.Settings.CountAsync()).Should().Be(2);
        }

        // RowVersion: ikki klient bir qatorni — ikkinchisi eskirgan versiya bilan → konflikt.
        string version;
        await using (var db = Open())
        {
            var line = await db.Lines.SingleAsync(l => EF.Property<Guid>(l, ServerDb.InstallationColumn) == A);
            version = db.RowVersionOf(line);
            line.DaysWorked = 20;
            await db.SaveChangesAsync();
            db.RowVersionOf(line).Should().NotBe(version, "har yozuvda yangi versiya");
        }
        await using (var db = Open())
        {
            var line = await db.Lines.SingleAsync(l => EF.Property<Guid>(l, ServerDb.InstallationColumn) == A);
            db.ExpectRowVersion(line, version).Should().BeTrue();
            line.DaysWorked = 21;
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateConcurrencyException>("eski versiya ustiga yozilmaydi");
        }
        await using (var db = Open())
        {
            (await db.Lines.SingleAsync(l => EF.Property<Guid>(l, ServerDb.InstallationColumn) == A)).DaysWorked.Should().Be(20);
            (await db.Lines.SingleAsync(l => EF.Property<Guid>(l, ServerDb.InstallationColumn) == B)).DaysWorked.Should().Be(22.5m, "boshqa o'rnatma tegilmagan");
        }

        // Login o'rnatma ichida yagona (katta-kichik harf farqsiz kalit), boshqa o'rnatmada takrorlanishi mumkin.
        await using (var db = Open())
        {
            db.Users.Add(new UserAccount { Id = Guid.NewGuid(), InstallationId = A, Login = "admin", LoginKey = "admin", Name = "Admin", Role = Contracts.V2.UserRole.Admin, PasswordHash = "x", CreatedAt = DateTimeOffset.UtcNow });
            db.Users.Add(new UserAccount { Id = Guid.NewGuid(), InstallationId = B, Login = "Admin", LoginKey = "admin", Name = "Admin", Role = Contracts.V2.UserRole.Admin, PasswordHash = "x", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using (var db = Open())
        {
            db.Users.Add(new UserAccount { Id = Guid.NewGuid(), InstallationId = A, Login = "ADMIN", LoginKey = "admin", Name = "X", Role = Contracts.V2.UserRole.Rahbar, PasswordHash = "x", CreatedAt = DateTimeOffset.UtcNow });
            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<DbUpdateException>();
        }
    }
}

public sealed class PayrollSchemaSqliteTests : PayrollSchemaScenarios, IDisposable
{
    private readonly TestServer _server = new();
    private readonly IServiceScope _scope;

    public PayrollSchemaSqliteTests()
    {
        _ = _server.CreateClient(); // server ishga tushadi — sxema (EnsureCreated)
        _scope = _server.Services.CreateScope();
    }

    public void Dispose()
    {
        _scope.Dispose();
        _server.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    protected override ServerDb Open() =>
        new(new DbContextOptionsBuilder<ServerDb>().UseSqlite(_scope.ServiceProvider.GetRequiredService<ServerDb>().Database.GetConnectionString()!).Options);

    [Fact]
    public Task Payroll_tables_are_scoped_by_installation_and_detect_row_conflicts() => Seed_and_scope_by_installation_and_detect_conflicts();
}

public sealed class PayrollSchemaPostgresTests : PayrollSchemaScenarios, IAsyncLifetime
{
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");
    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);
    private string Connection => new NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString;

    protected override ServerDb Open() => new(new DbContextOptionsBuilder<ServerDb>().UseNpgsql(Connection).Options);

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Admin))
            return;
        await using var db = Open();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrWhiteSpace(Admin))
            return;
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(Admin);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    public async Task Payroll_tables_are_scoped_by_installation_and_detect_row_conflicts()
    {
        await Seed_and_scope_by_installation_and_detect_conflicts();
        await using var conn = new NpgsqlConnection(Connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """SELECT data_type FROM information_schema.columns WHERE table_name = 'Advances' AND column_name = 'CreatedAt'""", conn);
        (await cmd.ExecuteScalarAsync()).Should().Be("timestamp with time zone");
    }
}
