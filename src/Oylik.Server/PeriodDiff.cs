using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Server.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server;

/// <summary>
/// R2 (PG17 mashqi): <c>admin period-diff --installation &lt;B&gt; --year &lt;yyyy&gt; --month &lt;m&gt; --against &lt;eksport.json&gt;</c> — eski desktop
/// eksport faylidagi shu oy qatorlarini serverdagi HOZIRGI qatorlar bilan solishtiradi. «Hozirgi» — GET period ko'rsatadigani: ochiq
/// oyda jadvalli qatorlar davomatdan qayta hisoblangan (saqlanmaydi). merge → import tartibida A'dan ko'chgan voqealar ochiq oyning
/// jadvalli qatorlarini o'zgartiradi — bu kutilgan; operatorga tabel bo'yicha ro'yxat kerak.
/// <list type="bullet">
/// <item>Fayl qiymati: jadvalli — Jami = BasePay + OvertimePay va WorkedMinutes; kunbay — DaysWorked, DailyRate va Jami (Core
/// <see cref="Domain.PayrollLine.Total"/>, R2 qoidasi bilan).</item>
/// <item>Faqat farqli qatorlar: <c>tabel N · Jadval|Kunbay · fayl … → server … · farq</c>; oxirida jami farq va «kunbay qatorda farq».
/// ISM CHIQMAYDI (tabel yo'q bo'lsa — xodim Id'si).</item>
/// <item>Faqat o'qiydi (texnik rejimda ham ishlaydi). Fayl konteynerga <c>docker cp</c> bilan beriladi.</item>
/// <item>H1: oydagi tirik voqealar orasida «yaqin takror» (bir xodim, bir tur, ≤ 2 daqiqa, boshqa Id) — soni va tabellar
/// (<c>Yaqin takror (≤2 daq): N — tabel 5 (2), 12 (1)</c>), manbasi farqli juftlar soni.</item>
/// <item>Kod: kunbay qatorda farq (rejimi o'zgargan yoki faqat serverda bor kunbay qator ham), faylda bor, serverda yo'q qator yoki yaqin
/// takror → <see cref="Stop"/> (to'xtash); aks holda 0. Fayl/argument xatosi — <see cref="AdminCli.Failed"/>/<see cref="AdminCli.Usage"/>.</item>
/// </list>
/// </summary>
public static class PeriodDiff
{
    public const string Usage = "period-diff --installation <id> --year <yyyy> --month <m> --against <eksport.json>";

    /// <summary>To'xtash: kunbay qatorda farq, faylda bor, serverda yo'q qator yoki yaqin takror voqea.</summary>
    public const int Stop = 3;

    public sealed record Request(Guid Installation, int Year, int Month, string Against);

    /// <summary>Argumentlar (2-indeksdan). Xato bo'lsa — sababi.</summary>
    public static (Request? Request, string? Error) Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var name = args[i];
            if (!name.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length
                || name[2..] is not ("installation" or "year" or "month" or "against"))
                return (null, $"Noto'g'ri argument: {name}");
            values[name[2..]] = args[++i];
        }
        if (!values.TryGetValue("installation", out var idText) || !Guid.TryParse(idText, out var id))
            return (null, "--installation <id> kerak.");
        if (!values.TryGetValue("year", out var yearText) || !int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || year is < 2000 or > 2100)
            return (null, "--year <yyyy> kerak.");
        if (!values.TryGetValue("month", out var monthText) || !int.TryParse(monthText, NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            || month is < 1 or > 12)
            return (null, "--month <1–12> kerak.");
        if (!values.TryGetValue("against", out var path) || string.IsNullOrWhiteSpace(path))
            return (null, "--against <eksport.json> kerak.");
        return (new Request(id, year, month, path), null);
    }

    /// <summary>AdminCli'dan: argumentlar (<c>admin period-diff …</c>), natija — chiqish kodi.</summary>
    public static async Task<int> RunAsync(string[] args, ServerDb db, TimeProvider clock, TimeZoneInfo zone, TextWriter output)
    {
        var (request, error) = Parse(args);
        if (request is null)
        {
            output.WriteLine(error);
            output.WriteLine("Foydalanish: dotnet Oylik.Server.dll admin " + Usage);
            return AdminCli.Usage;
        }
        return await RunAsync(request, db, clock, zone, output);
    }

    private sealed record Row(Guid EmployeeId, int Tabel, bool Schedule, long Total, int WorkedMinutes, decimal Days, long DailyRate);

    public static async Task<int> RunAsync(Request request, ServerDb db, TimeProvider clock, TimeZoneInfo zone, TextWriter output)
    {
        var month = new Domain.MonthKey(request.Year, request.Month);
        var label = $"{month.Year}-{month.Month:00}";

        // ---------- Fayl ----------
        List<Row> file;
        try
        {
            file = await ReadFileAsync(request.Against, month);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or BadFile)
        {
            output.WriteLine($"Fayl o'qilmadi ({request.Against}): {ex.Message}");
            return AdminCli.Failed;
        }
        if (file.Count == 0)
        {
            output.WriteLine($"Faylda {label} oyi (yoki uning qatorlari) yo'q — solishtirib bo'lmaydi.");
            return AdminCli.Failed;
        }

        // ---------- Server (GET period bilan bir xil yo'l; hech narsa saqlanmaydi) ----------
        if (!await db.Installations.AsNoTracking().AnyAsync(i => i.Id == request.Installation))
        {
            output.WriteLine($"O'rnatma topilmadi: {request.Installation}");
            return AdminCli.Failed;
        }
        var ws = new PayrollWorkspace(db, clock, Microsoft.Extensions.Options.Options.Create(new ServerOptions { TimeZone = zone.Id }));
        Domain.PayrollPeriod? period;
        try
        {
            await ws.LoadAsync(request.Installation);
            ws.RecalculateOpenSchedules();
            period = ws.FindPeriod(month);
        }
        catch (Exception ex) when (ex is Domain.DomainException or OverflowException)
        {
            output.WriteLine($"Server qatorlari hisoblanmadi: {ex.Message}");
            return AdminCli.Failed;
        }
        var server = (period?.Lines ?? []).Select(l => new Row(l.EmployeeId, ws.EmployeeOf(l).TabelNo, l.IsSchedule, l.Total,
                l.WorkedMinutes, l.DaysWorked, l.DailyRate))
            .ToDictionary(r => r.EmployeeId);

        // ---------- Solishtirish ----------
        output.WriteLine($"Oy {label} · o'rnatma {request.Installation} · fayl {file.Count} qator, server {server.Count} qator"
                         + (period is null ? " (serverda bu oy yo'q)" : period.IsClosed ? " (yopiq)" : " (ochiq)"));
        var rows = new List<string>();
        long difference = 0;
        bool dailyDiffers = false;
        var missing = 0;
        foreach (var f in file.OrderBy(r => r.Tabel).ThenBy(r => r.EmployeeId))
        {
            if (!server.Remove(f.EmployeeId, out var s))
            {
                rows.Add($"{Tabel(f)} · {Kind(f)} · fayl {Value(f)} → serverda yo'q · farq {Signed(-f.Total)}");
                difference -= f.Total;
                missing++;
                continue;
            }
            if (Same(f, s))
                continue;
            dailyDiffers |= !f.Schedule || !s.Schedule;
            difference += s.Total - f.Total;
            var kind = f.Schedule == s.Schedule ? Kind(f) : $"{Kind(f)}→{Kind(s)}";
            rows.Add($"{Tabel(s)} · {kind} · fayl {Value(f)} → server {Value(s)} · farq {Signed(s.Total - f.Total)}");
        }
        foreach (var s in server.Values.OrderBy(r => r.Tabel).ThenBy(r => r.EmployeeId))
        {
            dailyDiffers |= !s.Schedule;
            difference += s.Total;
            rows.Add($"{Tabel(s)} · {Kind(s)} · faylda yo'q → server {Value(s)} · farq {Signed(s.Total)}");
        }

        foreach (var row in rows)
            output.WriteLine("  " + row);
        output.WriteLine(rows.Count == 0 ? "Farq yo'q — server qatorlari fayl bilan aynan mos." : $"Farqli qatorlar: {rows.Count}");
        output.WriteLine($"Jami farq (server − fayl): {Signed(difference)} so'm");
        output.WriteLine($"Kunbay qatorda farq: {(dailyDiffers ? "bor" : "yo'q")}");
        if (missing > 0)
            output.WriteLine($"Faylda bor, serverda yo'q: {missing} qator");

        // ---------- H1: yaqin takror voqealar (eski desktopdagi qo'lda/terminal voqeasi A'dagisidan boshqa Id bilan) ----------
        var tabelOf = ws.Staff.ToDictionary(e => e.Id, e => e.TabelNo);
        var duplicates = await NearDuplicatesAsync(db, request.Installation, month, ws.Zone);
        var byEmployee = duplicates.GroupBy(d => d.EmployeeId)
            .Select(g => (Tabel: tabelOf.GetValueOrDefault(g.Key), Employee: g.Key, Count: g.Count()))
            .OrderBy(x => x.Tabel).ThenBy(x => x.Employee)
            .Select(x => x.Tabel > 0 ? $"{x.Tabel} ({x.Count})" : $"xodim {x.Employee} ({x.Count})");
        output.WriteLine($"Yaqin takror (≤{NearMinutes} daq): {duplicates.Count}"
                         + (duplicates.Count > 0 ? " — tabel " + string.Join(", ", byEmployee) : ""));
        if (duplicates.Count(d => d.OtherSource) is > 0 and var otherSource)
            output.WriteLine($"  shundan manbasi farqli (qurilma ↔ qo'lda/boshqa qurilma): {otherSource}");

        if (dailyDiffers || missing > 0 || duplicates.Count > 0)
        {
            output.WriteLine("TO'XTASH: kunbay qatorda farq, yo'qolgan qator yoki yaqin takror voqea — import natijasini tekshirmasdan davom etmang.");
            return Stop;
        }
        return AdminCli.Ok;
    }

    /// <summary>Yaqin takror oralig'i: bir xodim, bir tur, shuncha daqiqa ichida, boshqa Id.</summary>
    public const int NearMinutes = 2;

    private sealed record Duplicate(Guid EmployeeId, bool OtherSource);

    /// <summary>
    /// H1: oydagi (mahalliy zona chegaralari) tirik voqealar orasida «yaqin takror» juftlari — bir xodim, bir tur, ≤ <see cref="NearMinutes"/>
    /// daqiqa, boshqa Id. Har xodim/tur bo'yicha vaqt tartibida qo'shni juftlar (3 ta ketma-ket — 2 juft); bekor qilinganlar hisoblanmaydi.
    /// Chegaradagi juft (biri oy ichida) ham hisoblanadi. merge faqat aniq (xodim, tur, tick) bo'yicha birlashtiradi, import-legacy — Id bo'yicha.
    /// </summary>
    private static async Task<List<Duplicate>> NearDuplicatesAsync(ServerDb db, Guid installation, Domain.MonthKey month, TimeZoneInfo zone)
    {
        var near = TimeSpan.FromMinutes(NearMinutes);
        DateTimeOffset Midnight(DateOnly day)
        {
            var local = day.ToDateTime(TimeOnly.MinValue);
            return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
        }
        var (start, end) = (Midnight(month.FirstDay), Midnight(month.Next().FirstDay));
        var (from, to) = (start - near, end + near);
        var events = await db.Events.AsNoTracking()
            .Where(e => e.InstallationId == installation && !e.IsVoided && e.OccurredAtUtc >= from && e.OccurredAtUtc < to)
            .Select(e => new { e.Id, e.EmployeeId, e.Type, e.OccurredAtUtc, e.DeviceId })
            .ToListAsync();
        var result = new List<Duplicate>();
        foreach (var group in events.GroupBy(e => (e.EmployeeId, e.Type)))
        {
            var ordered = group.OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.Id).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                var (a, b) = (ordered[i - 1], ordered[i]);
                if (b.OccurredAtUtc - a.OccurredAtUtc <= near && (a.OccurredAtUtc >= start && a.OccurredAtUtc < end || b.OccurredAtUtc >= start && b.OccurredAtUtc < end))
                    result.Add(new Duplicate(group.Key.EmployeeId, a.DeviceId != b.DeviceId));
            }
        }
        return result;
    }

    private sealed class BadFile(string message) : Exception(message);

    private static async Task<List<Row>> ReadFileAsync(string path, Domain.MonthKey month)
    {
        LegacyExportDto? dto;
        await using (var stream = File.OpenRead(path))
            dto = await JsonSerializer.DeserializeAsync<LegacyExportDto>(stream, Api.Json);
        if (dto?.Tables is null)
            throw new BadFile("eksport fayli emas.");
        if (dto.SchemaVersion != LegacyImportEndpoints.SupportedSchemaVersion)
            throw new BadFile($"eksport versiyasi {dto.SchemaVersion} — server {LegacyImportEndpoints.SupportedSchemaVersion} ni kutadi.");

        List<T> Table<T>(string name) => dto.Tables.TryGetValue(name, out var json)
            ? json.Deserialize<List<T>>(Api.Json) ?? []
            : throw new BadFile($"jadval yo'q: {name}");
        var tabel = Table<Domain.Employee>("Employees").ToDictionary(e => e.Id, e => e.TabelNo);
        if (Table<Domain.PayrollPeriod>("Periods").FirstOrDefault(p => p.Year == month.Year && p.Month == month.Month) is not { } period)
            return [];
        return Table<Domain.PayrollLine>("Lines").Where(l => l.PeriodId == period.Id)
            .Select(l => new Row(l.EmployeeId, tabel.GetValueOrDefault(l.EmployeeId), l.IsSchedule, l.Total, l.WorkedMinutes, l.DaysWorked, l.DailyRate))
            .ToList();
    }

    private static bool Same(Row f, Row s) =>
        f.Schedule == s.Schedule && f.Total == s.Total
        && (f.Schedule ? f.WorkedMinutes == s.WorkedMinutes : f.Days == s.Days && f.DailyRate == s.DailyRate);

    private static string Tabel(Row r) => r.Tabel > 0 ? $"tabel {r.Tabel}" : $"tabelsiz (xodim {r.EmployeeId})";

    private static string Kind(Row r) => r.Schedule ? "Jadval" : "Kunbay";

    private static string Value(Row r) => r.Schedule
        ? $"{Money(r.Total)} / {r.WorkedMinutes} daq"
        : $"{Money(r.Total)} / {r.Days.ToString("0.##", CultureInfo.InvariantCulture)} kun × {Money(r.DailyRate)}";

    private static string Money(long value) => value.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', ' ');

    private static string Signed(long value) => value > 0 ? "+" + Money(value) : Money(value);
}
