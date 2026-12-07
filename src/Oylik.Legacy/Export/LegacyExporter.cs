using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;

namespace Oylik.Legacy.Export;

/// <summary>
/// Bosqich 7 ko'chirish (docs/api-v2.md §7): <c>Oylik.exe --export-legacy &lt;oylik.db&gt; &lt;chiqish.json&gt;</c>.
/// Desktop bazasining barcha 15 jadvali Id'lari bilan JSON'ga (server <c>POST /api/v2/admin/import-legacy</c> o'qiydi) va
/// xulosa (jadval sonlari + oy bo'yicha Jami/Avans/Qoldiq) — import javobi bilan bir xil formatda, solishtirish uchun.
/// Baza faqat o'qiladi. Sirlar yozilmaydi: PIN hash/salt, server kaliti (ApiKey), ServerUrl.
/// </summary>
public static class LegacyExporter
{
    public const int SchemaVersion = 1;

    /// <summary>Jadval nomlari (OylikDbContext DbSet nomlari) — server importi shu nomlarni o'qiydi.</summary>
    public static readonly IReadOnlyList<string> TableNames =
    [
        "Settings", "Branches", "Schedules", "Employees", "EmployeeTombstones", "ScheduleAssignments", "ScheduleOverrides",
        "ExcusedDays", "Periods", "Lines", "Advances", "AttendanceEvents", "Devices", "Audit", "RolePins",
    ];

    public sealed record Result(LegacyExportDto Export, ImportLegacyResponse Summary);

    public static Task<Result> ExportAsync(string dbPath, TimeProvider clock, CancellationToken ct = default) =>
        ExportAsync(dbPath, clock, afterPeriodsRead: null, ct);

    /// <summary>-wal fayli bor (bo'sh emas) — baza yopilmagan yoki to'liq saqlanmagan bo'lishi mumkin.</summary>
    public static bool HasPendingWal(string dbPath) => new FileInfo(dbPath + "-wal") is { Exists: true, Length: > 0 };

    /// <param name="afterPeriodsRead">Faqat testlar: oylar o'qilgach (boshqa jadvallardan oldin) — eksport paytida yozuv sinovi.</param>
    internal static async Task<Result> ExportAsync(string dbPath, TimeProvider clock, Func<Task>? afterPeriodsRead, CancellationToken ct = default)
    {
        if (!File.Exists(dbPath))
            throw new FileNotFoundException("Baza topilmadi.", dbPath);
        var options = new DbContextOptionsBuilder<OylikDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString())
            .Options;
        await using var db = new OylikDbContext(options);
        var pending = await db.Database.GetPendingMigrationsAsync(ct);
        if (pending.Any())
            throw new InvalidOperationException("Baza eski versiyada — avval shu Oylik.exe ni bir marta oching (baza yangilansin), keyin eksport qiling.");

        // B4 (4a): -wal'da saqlanmagan o'zgarish — Oylik.exe ochiq yoki nusxa -wal'siz olinishi mumkin (tekshirib ko'rish uchun ogohlantirish)
        var walPending = HasPendingWal(dbPath);

        // B4 (4a): hamma jadval BITTA o'qish tranzaksiyasida (WAL — bitta holat): eksport paytida Oylik.exe yozsa ham jadvallar o'zaro
        // mos (qatori yo'q avans yoki xulosadan farqli jadval bo'lmaydi). Deferred — faqat o'qiydi (read-only bazada IMMEDIATE bo'lmaydi).
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await connection.OpenAsync(ct);
        await using var snapshot = connection.BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(snapshot, ct);

        var settings = await db.Settings.AsNoTracking().ToListAsync(ct);
        foreach (var s in settings)
        {
            s.ApiKey = null;
            s.ServerUrl = null;
            s.LocalServerUrl = null;
        }
        var periods = await db.Periods.AsNoTracking().ToListAsync(ct);
        if (afterPeriodsRead is not null)
            await afterPeriodsRead();
        var lines = await db.Lines.AsNoTracking().ToListAsync(ct);
        var advances = await db.Advances.AsNoTracking().ToListAsync(ct);

        var tables = new Dictionary<string, JsonElement>();
        var counts = new List<TableCountDto>();
        void Add<T>(string name, IReadOnlyCollection<T> rows)
        {
            tables[name] = JsonSerializer.SerializeToElement(rows, Api.Json);
            counts.Add(new TableCountDto(name, rows.Count));
        }

        Add("Settings", settings);
        Add("Branches", await db.Branches.AsNoTracking().ToListAsync(ct));
        Add("Schedules", await db.Schedules.AsNoTracking().ToListAsync(ct));
        Add("Employees", await db.Employees.AsNoTracking().ToListAsync(ct));
        Add("EmployeeTombstones", await db.EmployeeTombstones.AsNoTracking().ToListAsync(ct));
        Add("ScheduleAssignments", await db.ScheduleAssignments.AsNoTracking().ToListAsync(ct));
        Add("ScheduleOverrides", await db.ScheduleOverrides.AsNoTracking().ToListAsync(ct));
        Add("ExcusedDays", await db.ExcusedDays.AsNoTracking().ToListAsync(ct));
        Add("Periods", periods.Select(p => new { p.Id, p.Year, p.Month, p.Status, p.ClosedAt }).ToList());
        Add("Lines", lines.Select(Flat).ToList());
        Add("Advances", advances);
        Add("AttendanceEvents", await db.AttendanceEvents.AsNoTracking().ToListAsync(ct));
        Add("Devices", await db.Devices.AsNoTracking().ToListAsync(ct));
        Add("Audit", await db.Audit.AsNoTracking().OrderBy(a => a.Id).ToListAsync(ct));
        Add("RolePins", (await db.RolePins.AsNoTracking().ToListAsync(ct)).Select(r => new { r.Role, r.UpdatedAt }).ToList()); // hash/salt — yo'q

        // Oy yig'indilari: qatorlarga avanslar biriktiriladi (Core PeriodSummary — server importi bilan bir xil formula)
        var byLine = advances.ToLookup(a => a.PayrollLineId);
        foreach (var line in lines)
            line.Advances = byLine[line.Id].ToList();
        var byPeriod = lines.ToLookup(l => l.PeriodId);
        var sums = periods.Select(p => SumsOf(p.Year, p.Month, byPeriod[p.Id])).OrderBy(s => s.Year).ThenBy(s => s.Month).ToList();

        var warnings = new List<string>();
        if (walPending)
            warnings.Add("Bazaning -wal fayli bor: Oylik.exe ochiq bo'lishi yoki nusxa -wal/-shm fayllarisiz olingan bo'lishi mumkin. "
                         + "Oylik.exe ni yoping va qayta eksport qiling (nusxa olsangiz — oylik.db-wal va oylik.db-shm bilan birga).");
        if (counts.Single(c => c.Name == "RolePins").Rows > 0)
            warnings.Add("Rol PIN'lari ko'chirilmaydi — serverda foydalanuvchi hisoblari ishlatiladi.");
        var export = new LegacyExportDto(SchemaVersion, clock.GetUtcNow(), Path.GetFileName(dbPath), tables);
        return new Result(export, new ImportLegacyResponse(counts, sums, warnings));
    }

    /// <summary>Qator — navigatsiyalarsiz (Employee, Advances) va hisoblangan xossalarsiz.</summary>
    private static object Flat(PayrollLine l) => new
    {
        l.Id, l.PeriodId, l.EmployeeId, l.MonthlySalary, l.DailyRate, l.DaysWorked, l.Note, l.BranchId, l.PayMode,
        l.PlannedMinutes, l.WorkedMinutes, l.LateMinutes, l.EarlyLeaveMinutes, l.OvertimeMinutes, l.BasePay, l.OvertimePay,
        l.GraceMinutes, l.OvertimePolicy, l.OvertimeValue,
    };

    /// <summary>Server importi bilan bir xil: Core <see cref="PeriodSummary"/>.</summary>
    public static PeriodSumsDto SumsOf(int year, int month, IEnumerable<PayrollLine> lines)
    {
        var s = PeriodSummary.Of(lines);
        return new PeriodSumsDto(year, month, s.Total, s.AdvanceTotal, s.Remainder, s.DaysWorked);
    }

    /// <summary>CLI: eksport fayli va yonida <c>.summary.json</c> (xulosa). Chiqish kodi 0 — muvaffaqiyat.</summary>
    public static async Task<int> RunCliAsync(string[] args, TimeProvider clock, TextWriter log)
    {
        var i = Array.IndexOf(args, "--export-legacy");
        if (i < 0 || i + 2 >= args.Length)
        {
            await log.WriteLineAsync("Foydalanish: Oylik.LegacyExport.exe <oylik.db> <chiqish.json>");
            return 2;
        }
        var (dbPath, outPath) = (Path.GetFullPath(args[i + 1]), Path.GetFullPath(args[i + 2]));
        try
        {
            var result = await ExportAsync(dbPath, clock);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!); // chiqish papkasi hali yo'q bo'lishi mumkin (fleshka, yangi papka)
            await WriteJsonAsync(outPath, result.Export);
            var summaryPath = SummaryPathOf(outPath);
            await WriteJsonAsync(summaryPath, result.Summary);
            await log.WriteLineAsync($"Eksport: {outPath}; xulosa: {summaryPath}");
            foreach (var warning in result.Summary.Warnings)
                await log.WriteLineAsync($"Ogohlantirish: {warning}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or SqliteException)
        {
            await log.WriteLineAsync($"Eksport xatosi: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Vosita argumentlari: <c>&lt;db&gt; &lt;json&gt;</c> yoki <c>--export-legacy &lt;db&gt; &lt;json&gt;</c> → <see cref="RunCliAsync"/> ko'rinishi.</summary>
    public static string[] CliArgs(string[] args) =>
        Array.IndexOf(args, "--export-legacy") >= 0 ? args : ["--export-legacy", .. args];

    public static string SummaryPathOf(string outPath) => Path.ChangeExtension(outPath, null) + ".summary.json";

    private static async Task WriteJsonAsync<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        await using (var stream = File.Create(tmp))
            await JsonSerializer.SerializeAsync(stream, value, Api.Json);
        File.Move(tmp, path, overwrite: true);
    }
}
