using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Oylik.Server.Tests;

/// <summary>
/// Events.OccurredAt matn → timestamptz migratsiyasi mijozning 16.11 dumpi tuzilmasida (Initial migratsiyadan keyingi sxema):
/// eski qatorlar ikki formatda (+00:00 / +05:00) — o'tgandan keyin hammasi saqlanadi, offset aynan qaytadi, bazada saralash
/// vaqt bo'yicha to'g'ri (matn bo'yicha emas). Faqat <c>OYLIK_TEST_PG</c> berilganda ishlaydi.
/// </summary>
public sealed class PostgresMigrationTests : IAsyncLifetime
{
    private const string InitialMigration = "20261115035216_Initial";
    private readonly string _database = "oylik_test_" + Guid.NewGuid().ToString("N");

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);
    private string Connection => new NpgsqlConnectionStringBuilder(Admin) { Database = _database }.ConnectionString;

    public Task InitializeAsync() => Task.CompletedTask;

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

    private ServerDb Open() => new(new DbContextOptionsBuilder<ServerDb>().UseNpgsql(Connection).Options);

    [PostgresFact]
    public async Task Text_occurred_at_from_the_16_11_schema_becomes_timestamptz_and_keeps_every_row()
    {
        await using (var db = Open())
            await db.GetService<IMigrator>().MigrateAsync(InitialMigration); // 16.11 dumpi tuzilmasi

        var installation = Guid.NewGuid();
        var employee = Guid.NewGuid();
        // Eski server yozgan matnlar: DateTimeOffset.ToString("O") — telefon (+05:00) va UTC (+00:00) aralash.
        // Matn bo'yicha «2026-11-16T03:30…+00:00» < «2026-11-16T08:00…+05:00» — lekin haqiqiy vaqtda 08:00+05 = 03:00Z oldinroq.
        (Guid Id, long Seq, string Text)[] rows =
        [
            (Guid.NewGuid(), 1, "2026-11-16T08:00:00.0000000+05:00"),
            (Guid.NewGuid(), 2, "2026-11-16T03:30:00.0000000+00:00"),
            (Guid.NewGuid(), 3, "2026-11-16T18:12:34.5678901+05:00"),
            (Guid.NewGuid(), 4, "2026-11-15T23:59:59.0000000-03:30"),
        ];
        await using (var conn = new NpgsqlConnection(Connection))
        {
            await conn.OpenAsync();
            foreach (var (id, seq, text) in rows)
            {
                await using var cmd = new NpgsqlCommand(
                    """INSERT INTO "Events" ("Id","Seq","InstallationId","EmployeeId","Type","OccurredAt","DeviceId","ReceivedAt","IsVoided","VoidedAt","VoidReason") """ +
                    """VALUES (@id, @seq, @inst, @emp, 'In', @at, NULL, @received, @voided, NULL, NULL)""", conn);
                cmd.Parameters.AddWithValue("id", id);
                cmd.Parameters.AddWithValue("seq", seq);
                cmd.Parameters.AddWithValue("inst", installation);
                cmd.Parameters.AddWithValue("emp", employee);
                cmd.Parameters.AddWithValue("at", text);
                cmd.Parameters.AddWithValue("received", DateTimeOffset.Parse(text).UtcTicks);
                cmd.Parameters.AddWithValue("voided", seq == 3);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var db = Open())
        {
            await db.Database.MigrateAsync();
            (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();

            var events = await db.Events.AsNoTracking().OrderBy(e => e.OccurredAtUtc).ToListAsync();
            events.Should().HaveCount(rows.Length, "eski qatorlar saqlanadi");
            foreach (var (id, _, text) in rows)
            {
                var expected = DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
                var e = events.Single(x => x.Id == id);
                e.OccurredAt.Offset.Should().Be(expected.Offset, $"«{text}» offset'i saqlanadi");
                e.OccurredAt.UtcTicks.Should().BeCloseTo(expected.UtcTicks, 10, "PostgreSQL mikrosekundgacha");
                e.ToDto().OccurredAt.Offset.Should().Be(expected.Offset);
                e.ToDto().OccurredAt.UtcTicks.Should().BeCloseTo(expected.UtcTicks, 10);
                e.ReceivedAt.UtcTicks.Should().Be(expected.UtcTicks);
            }
            events.Single(x => x.Seq == 3).IsVoided.Should().BeTrue();
            events.Select(e => e.Seq).Should().Equal([1, 4, 2, 3], "bazada saralash — haqiqiy vaqt bo'yicha");
        }

        // Ustun turi haqiqatan timestamptz
        await using (var conn = new NpgsqlConnection(Connection))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                """SELECT data_type FROM information_schema.columns WHERE table_name = 'Events' AND column_name = 'OccurredAt'""", conn);
            (await cmd.ExecuteScalarAsync()).Should().Be("timestamp with time zone");
        }

        // Yangi yozuv: offset bilan yoziladi va qaytadi
        var fresh = new DateTimeOffset(2026, 12, 5, 9, 41, 0, TimeSpan.FromHours(5));
        await using (var db = Open())
        {
            db.Events.Add(new AttendanceEvent
            {
                Id = Guid.NewGuid(), Seq = 5, InstallationId = installation, EmployeeId = employee, Type = Contracts.AttendanceType.Out,
                OccurredAt = fresh, ReceivedAt = fresh,
            });
            await db.SaveChangesAsync();
        }
        await using (var db = Open())
        {
            var stored = (await db.Events.AsNoTracking().SingleAsync(e => e.Seq == 5)).OccurredAt;
            stored.Should().Be(fresh);
            stored.Offset.Should().Be(TimeSpan.FromHours(5));
        }

        // Orqaga (Down) — avvalgi matn formati
        await using (var db = Open())
            await db.GetService<IMigrator>().MigrateAsync("20261203073318_ServerIdentity");
        await using (var conn = new NpgsqlConnection(Connection))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""SELECT "OccurredAt" FROM "Events" WHERE "Seq" = 1""", conn);
            (await cmd.ExecuteScalarAsync()).Should().Be("2026-11-16T08:00:00.0000000+05:00");
        }
    }

    private async Task<string> TokenHashAsync(Guid installation, Guid id)
    {
        await using var conn = new NpgsqlConnection(Connection);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""SELECT "TokenHash" FROM "Devices" WHERE "InstallationId" = @i AND "Id" = @id""", conn);
        cmd.Parameters.AddWithValue("i", installation);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Reja §0.4: Devices kaliti (InstallationId, Id). 16.11 dumpi tuzilmasidagi qatorlar (telefon + eski formatdagi terminal) saqlanadi,
    /// terminal TokenHash yangi formatga o'tadi, telefon xeshi o'zgarmaydi; shundan keyin bir xil terminal Id ikkinchi o'rnatmada yoziladi;
    /// orqaga (Down) — eski format.
    /// </summary>
    [PostgresFact]
    public async Task Devices_key_becomes_per_installation_and_keeps_rows_from_the_16_11_schema()
    {
        await using (var db = Open())
            await db.GetService<IMigrator>().MigrateAsync(InitialMigration);

        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var (phone, terminal) = (Guid.NewGuid(), Guid.NewGuid());
        var phoneHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(phone.ToByteArray())).ToLowerInvariant();
        await using (var conn = new NpgsqlConnection(Connection))
        {
            await conn.OpenAsync();
            foreach (var (id, name, hash) in new[] { (phone, "Qorovul-1", phoneHash), (terminal, "Kirish", "terminal:" + terminal.ToString("N")) })
            {
                await using var cmd = new NpgsqlCommand(
                    """INSERT INTO "Devices" ("Id","InstallationId","Name","TokenHash","PairedAt","LastSeenAt","IsActive") VALUES (@id, @i, @n, @h, 1, NULL, TRUE)""", conn);
                cmd.Parameters.AddWithValue("id", id);
                cmd.Parameters.AddWithValue("i", a);
                cmd.Parameters.AddWithValue("n", name);
                cmd.Parameters.AddWithValue("h", hash);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var db = Open())
        {
            await db.Database.MigrateAsync();
            (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
            (await db.Devices.AsNoTracking().CountAsync()).Should().Be(2, "eski qatorlar saqlanadi");
        }
        (await TokenHashAsync(a, phone)).Should().Be(phoneHash, "telefon xeshi (Bearer tekshiruvi) o'zgarmaydi");
        (await TokenHashAsync(a, terminal)).Should().Be(TerminalDevices.TokenHashOf(a, terminal));

        // Orqaga va yana oldinga — ma'lumot aylanadi
        await using (var db = Open())
            await db.GetService<IMigrator>().MigrateAsync("20261206034347_Terminals");
        (await TokenHashAsync(a, terminal)).Should().Be("terminal:" + terminal.ToString("N"));
        await using (var db = Open())
            await db.Database.MigrateAsync();
        (await TokenHashAsync(a, terminal)).Should().Be(TerminalDevices.TokenHashOf(a, terminal));

        // Bir xil terminal Id ikkinchi o'rnatmada (agent qayta ulandi)
        await using (var db = Open())
        {
            var (allowed, changed) = await TerminalDevices.EnsureAsync(db, b, [terminal], DateTimeOffset.UtcNow);
            allowed.Should().Contain(terminal);
            changed.Should().BeTrue();
            await db.SaveChangesAsync();
            (await TerminalDevices.EnsureAsync(db, a, [phone], DateTimeOffset.UtcNow)).Allowed.Should().BeEmpty("shu o'rnatmaning telefoni terminal emas");
        }
        await using (var db = Open())
            (await db.Devices.AsNoTracking().Where(d => d.Id == terminal).Select(d => d.InstallationId).ToListAsync()).Should().BeEquivalentTo([a, b]);
    }
}
