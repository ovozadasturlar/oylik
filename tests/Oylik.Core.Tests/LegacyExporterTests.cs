using Microsoft.Data.Sqlite;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Legacy;
using Oylik.Legacy.Export;

namespace Oylik.Core.Tests;

/// <summary>
/// B4 (4a): eksport hamma jadvalni bitta o'qish tranzaksiyasida (WAL snapshot) o'qiydi — eksport paytida Oylik.exe yozsa ham jadvallar
/// va xulosa o'zaro mos; bazaning -wal fayli bo'lsa (Oylik.exe ochiq yoki nusxa -wal'siz) — xulosada va CLI'da ogohlantirish.
/// </summary>
public sealed class LegacyExporterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-exporter-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = TestClock.Default();
    private AppPaths Paths => new(_root);

    public LegacyExporterTests() => Paths.EnsureCreated();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<PayrollService> OpenAsync()
    {
        var service = new PayrollService(Paths, _clock);
        await service.InitializeAsync(dailyBackup: false);
        return service;
    }

    private static int Rows(LegacyExporter.Result result, string table) => result.Summary.Tables.Single(t => t.Name == table).Rows;

    [Fact]
    public async Task Export_reads_one_snapshot_and_warns_about_a_pending_wal()
    {
        var october = new MonthKey(2026, 10);
        Guid employeeId;
        using (var service = await OpenAsync())
        {
            var period = await service.CreatePeriodAsync(october);
            var employee = await service.CreateEmployeeInRosterAsync("Sinov Xodim", 3_000_000, null, null);
            employeeId = employee.Id;
            await service.AddAdvanceAsync(period, period.FindLine(employee.Id)!, new DateOnly(2026, 10, 5), 100_000, null);
        }
        SqliteConnection.ClearAllPools(); // Oylik.exe yopildi — WAL bazaga yozildi
        LegacyExporter.HasPendingWal(Paths.Database).Should().BeFalse();
        var closed = await LegacyExporter.ExportAsync(Paths.Database, _clock);
        Rows(closed, "Advances").Should().Be(1);
        closed.Summary.Warnings.Should().NotContain(w => w.Contains("-wal"));

        // Oylik.exe yana ochiq: o'zgarish -wal'da; eksport paytida (oylar o'qilgach) yana avans yoziladi.
        // «Boshqa jarayon» — hovuzsiz ulanish test oxirigacha ochiq: parallel test sinfi Dispose'da global SqliteConnection.ClearAllPools()
        // chaqirib servisning bo'sh ulanishini yopsa ham, bu bazaga oxirgi ulanish emas — SQLite checkpoint qilib -wal'ni o'chirmaydi.
        using var otherProcess = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Paths.Database, Pooling = false }.ToString());
        otherProcess.Open();
        using (var read = otherProcess.CreateCommand())
        {
            read.CommandText = "SELECT COUNT(*) FROM sqlite_master"; // WAL indeksini ochadi (ochilgan, lekin o'qimagan ulanish hisobga kirmaydi)
            read.ExecuteScalar();
        }
        using var open = await OpenAsync();
        await open.SaveSettingsAsync(s => s.CompanyName = "Sinov korxona");
        var oct = open.FindPeriod(october)!;
        var during = await LegacyExporter.ExportAsync(Paths.Database, _clock,
            afterPeriodsRead: () => open.AddAdvanceAsync(oct, oct.FindLine(employeeId)!, new DateOnly(2026, 10, 6), 200_000, null));
        Rows(during, "Advances").Should().Be(1, "bitta holat — oylar o'qilgan paytdagi");
        during.Summary.Sums.Single().Advance.Should().Be(100_000);
        during.Summary.Warnings.Should().Contain(w => w.Contains("-wal"), "Oylik.exe ochiq — o'zgarish hali -wal'da");

        var log = new StringWriter();
        (await LegacyExporter.RunCliAsync(["--export-legacy", Paths.Database, Path.Combine(_root, "chiqish.json")], _clock, log)).Should().Be(0);
        log.ToString().Should().Contain("Ogohlantirish:").And.Contain("-wal");
        Rows(await LegacyExporter.ExportAsync(Paths.Database, _clock), "Advances").Should().Be(2, "keyingi eksport yangi avansni ko'radi");
    }
}
