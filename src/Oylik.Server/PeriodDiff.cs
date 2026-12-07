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
/// <item>M1: farqli Jadval qatori (va faqat serverda bor Jadval qatori) shu xodimning oydagi voqealari bilan tushuntiriladi —
/// <c>tushuntirish: faylda yo'q K, bekor holati farqli V</c> (K — tirik, Id'si faylda yo'q; V — Id faylda bor, bekor holati boshqa).
/// K + V = 0 — farq voqeadan emas (import/sozlama).</item>
/// <item>H1: oydagi tirik voqealar orasida «yaqin takror» (bir xodim, bir tur, ≤ 2 daqiqa, boshqa Id) — soni va tabellar
/// (<c>Yaqin takror (≤2 daq): N — tabel 5 (2), 12 (1)</c>), manbasi farqli juftlar soni. M2: yopiq oyda — faqat ma'lumot
/// («(yopiq oy — ma'lumot)»: telefon v1 va eski qo'lda kiritilganlar A10 dan o'tmagan, haqiqiy tarix). M4: «Yaqin, turi boshqa» (toggle
/// terminal — bitta tap In va Out) — faqat ma'lumot.</item>
/// <item>Har juft alohida qatorda (oylik, 0.3.2: buxgalter o'tish kuni juftni Davomat'da ko'r-ko'rona qidirmasin; runbook §1.7 (4)):
/// <c>tabel 9 · 2026-10-06 · Keldi · 08:00:12 (fayl, qo'lda) ↔ 08:01:40 (merge, telefon) → bekor: 08:01:40</c>. Vaqt — o'rnatma zonasida,
/// soniyagacha; <c>fayl</c> — Id eksport faylida bor (noutbuk nusxasi), <c>merge</c> — yo'q (A'dan ko'chgan yoki eksportdan keyin kelgan);
/// manba — faqat turi (<c>qo'lda</c>, <c>telefon</c>, <c>terminal</c>, <c>qurilma</c>) — qurilma NOMI chiqmaydi (telefon nomida ism
/// bo'lishi mumkin). Belgi — merge nusxasi; ikkalasi fayl yoki ikkalasi merge, yoki vaqt va manba bir xil — «istalgan bittasi».
/// «Turi boshqa» juftlari — o'sha formatda, belgisiz. Hamma juft chiqadi (N &gt; 20 da ham), kod mantig'iga ta'sir qilmaydi.</item>
/// <item>Kod: kunbay qatorda farq (rejimi o'zgargan yoki faqat serverda bor kunbay qator ham), faylda bor, serverda yo'q qator, voqeasiz
/// Jadval farqi, yopiq oyda HAR QANDAY farq (R2: yopiq oylar aynan mos; tushuntirish tashxis uchun chiqadi) yoki ochiq oyda yaqin takror →
/// <see cref="Stop"/> (to'xtash); aks holda 0. Fayl/argument xatosi — <see cref="AdminCli.Failed"/>/<see cref="AdminCli.Usage"/>.</item>
/// </list>
/// </summary>
public static class PeriodDiff
{
    public const string Usage = "period-diff --installation <id> --year <yyyy> --month <m> --against <eksport.json>";

    /// <summary>To'xtash: kunbay qatorda farq, faylda bor, serverda yo'q qator, voqeasiz Jadval farqi, yopiq oyda farq yoki ochiq oyda yaqin takror.</summary>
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

    /// <summary>Eksport faylidagi oy: qatorlar va voqealar (Id → bekor qilinganmi; hamma oylar).</summary>
    private sealed record FileMonth(List<Row> Rows, Dictionary<Guid, bool> Events);

    /// <summary>Serverdagi voqea (oy oynasi ± <see cref="NearMinutes"/>, bekor qilinganlar ham).</summary>
    private sealed record Event(Guid Id, Guid EmployeeId, AttendanceType Type, DateTimeOffset At, Guid? DeviceId, bool IsVoided);

    /// <summary>Vaqt tartibidagi qo'shni ikki voqea (<see cref="A"/> oldin).</summary>
    private sealed record Pair(Event A, Event B)
    {
        public Guid EmployeeId => A.EmployeeId;
        public bool OtherSource => A.DeviceId != B.DeviceId;
    }

    /// <summary>Yaqin voqealar oralig'i: bir xodim, shuncha daqiqa ichida, boshqa Id.</summary>
    public const int NearMinutes = 2;

    private static readonly TimeSpan Near = TimeSpan.FromMinutes(NearMinutes);

    public static async Task<int> RunAsync(Request request, ServerDb db, TimeProvider clock, TimeZoneInfo zone, TextWriter output)
    {
        var month = new Domain.MonthKey(request.Year, request.Month);
        var label = $"{month.Year}-{month.Month:00}";

        // ---------- Fayl ----------
        FileMonth file;
        try
        {
            file = await ReadFileAsync(request.Against, month);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or BadFile)
        {
            output.WriteLine($"Fayl o'qilmadi ({request.Against}): {ex.Message}");
            return AdminCli.Failed;
        }
        if (file.Rows.Count == 0)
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
        var closed = period?.IsClosed == true;
        var (start, end) = MonthBounds(month, ws.Zone);
        var events = await EventsAsync(db, request.Installation, start - Near, end + Near);
        var explanations = Explanations(events, file.Events, start, end);

        // ---------- Solishtirish ----------
        output.WriteLine($"Oy {label} · o'rnatma {request.Installation} · fayl {file.Rows.Count} qator, server {server.Count} qator"
                         + (period is null ? " (serverda bu oy yo'q)" : closed ? " (yopiq)" : " (ochiq)"));
        var rows = new List<string>();
        long difference = 0;
        bool dailyDiffers = false;
        var missing = 0;
        var unexplained = 0;

        // M1: Jadval farqi shu xodimning oydagi voqealari bilan tushuntiriladi — tirik, Id'si faylda yo'q (K) yoki bekor holati farqli (V).
        // K + V = 0 — farq voqeadan emas (import/sozlama) → to'xtash.
        string Explain(Guid employee)
        {
            var (k, v) = explanations.GetValueOrDefault(employee);
            if (k + v > 0)
                return $" · tushuntirish: faylda yo'q {k}, bekor holati farqli {v}";
            unexplained++;
            return " · tushuntirish: faylda yo'q 0, bekor holati farqli 0 — voqeadan emas";
        }

        foreach (var f in file.Rows.OrderBy(r => r.Tabel).ThenBy(r => r.EmployeeId))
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
            rows.Add($"{Tabel(s)} · {kind} · fayl {Value(f)} → server {Value(s)} · farq {Signed(s.Total - f.Total)}"
                     + (f.Schedule && s.Schedule ? Explain(s.EmployeeId) : ""));
        }
        foreach (var s in server.Values.OrderBy(r => r.Tabel).ThenBy(r => r.EmployeeId))
        {
            dailyDiffers |= !s.Schedule;
            difference += s.Total;
            rows.Add($"{Tabel(s)} · {Kind(s)} · faylda yo'q → server {Value(s)} · farq {Signed(s.Total)}" + (s.Schedule ? Explain(s.EmployeeId) : ""));
        }

        foreach (var row in rows)
            output.WriteLine("  " + row);
        output.WriteLine(rows.Count == 0 ? "Farq yo'q — server qatorlari fayl bilan aynan mos." : $"Farqli qatorlar: {rows.Count}");
        output.WriteLine($"Jami farq (server − fayl): {Signed(difference)} so'm");
        output.WriteLine($"Kunbay qatorda farq: {(dailyDiffers ? "bor" : "yo'q")}");
        if (missing > 0)
            output.WriteLine($"Faylda bor, serverda yo'q: {missing} qator");
        if (unexplained > 0)
            output.WriteLine($"Jadval farqi voqeasiz (import/sozlama): {unexplained} qator");
        // R2 1-qoida: yopiq oy AYNAN mos — o'tkazish kuni import va period-diff orasida oy yopilmaydi, eksportdagi yopiq oy serverda ham
        // yopiq va muzlatilgan; farq faqat import xatosi (tushuntirish K, V tashxis uchun chiqadi, lekin to'xtatadi)
        var closedDiffs = closed ? rows.Count : 0;
        if (closedDiffs > 0)
            output.WriteLine($"Yopiq oyda farq: {closedDiffs} qator");

        // ---------- H1: yaqin voqealar (eski desktopdagi qo'lda/terminal voqeasi A'dagisidan boshqa Id bilan) ----------
        var tabelOf = ws.Staff.ToDictionary(e => e.Id, e => e.TabelNo);
        var sources = await SourcesAsync(db, request.Installation);
        var duplicates = NearPairs(events, start, end, sameType: true);
        output.WriteLine($"Yaqin takror (≤{NearMinutes} daq): {duplicates.Count}"
                         + (duplicates.Count > 0 ? " — tabel " + ByTabel(duplicates, tabelOf) + (closed ? " (yopiq oy — ma'lumot)" : "") : ""));
        // 0.3.2: har juft — qaysi nusxa bekor qilinadi (runbook §1.7 (4): merge nusxasi; yopiq oyda — ma'lumot, bekor qilish majburiy emas)
        foreach (var line in PairLines(duplicates, tabelOf, file.Events, sources, ws.Zone, mark: true))
            output.WriteLine("  " + line);
        if (duplicates.Count(d => d.OtherSource) is > 0 and var otherSource)
            output.WriteLine($"  shundan manbasi farqli (qurilma ↔ qo'lda/boshqa qurilma): {otherSource}");
        // M4: toggle terminal — bitta tap In va Out; faqat ma'lumot (belgisiz)
        var otherType = NearPairs(events, start, end, sameType: false);
        output.WriteLine($"Yaqin, turi boshqa (≤{NearMinutes} daq): {otherType.Count}"
                         + (otherType.Count > 0 ? " — tabel " + ByTabel(otherType, tabelOf) : ""));
        foreach (var line in PairLines(otherType, tabelOf, file.Events, sources, ws.Zone, mark: false))
            output.WriteLine("  " + line);

        // M2: yopiq oyda yaqin takror — haqiqiy tarix (telefon v1, eski qo'lda kiritilgan — A10 dan o'tmagan), faqat ma'lumot
        if (dailyDiffers || missing > 0 || unexplained > 0 || closedDiffs > 0 || (duplicates.Count > 0 && !closed))
        {
            output.WriteLine("TO'XTASH: kunbay qatorda farq, yo'qolgan qator, voqeasiz Jadval farqi, yopiq oyda farq yoki ochiq oyda yaqin takror — import natijasini tekshirmasdan davom etmang.");
            return Stop;
        }
        return AdminCli.Ok;
    }

    /// <summary>Oy chegaralari (mahalliy zona yarim tuni, UTC — Npgsql timestamptz).</summary>
    private static (DateTimeOffset Start, DateTimeOffset End) MonthBounds(Domain.MonthKey month, TimeZoneInfo zone)
    {
        DateTimeOffset Midnight(DateOnly day)
        {
            var local = day.ToDateTime(TimeOnly.MinValue);
            return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
        }
        return (Midnight(month.FirstDay), Midnight(month.Next().FirstDay));
    }

    private static async Task<List<Event>> EventsAsync(ServerDb db, Guid installation, DateTimeOffset from, DateTimeOffset to) =>
        await db.Events.AsNoTracking()
            .Where(e => e.InstallationId == installation && e.OccurredAtUtc >= from && e.OccurredAtUtc < to)
            .Select(e => new Event(e.Id, e.EmployeeId, e.Type, e.OccurredAtUtc, e.DeviceId, e.IsVoided))
            .ToListAsync();

    /// <summary>M1: xodim bo'yicha oy ichidagi voqealar — K: tirik, Id'si faylda yo'q; V: Id faylda bor, bekor holati farqli.</summary>
    private static Dictionary<Guid, (int Missing, int Voided)> Explanations(List<Event> events, Dictionary<Guid, bool> file, DateTimeOffset start, DateTimeOffset end) =>
        events.Where(e => e.At >= start && e.At < end)
            .GroupBy(e => e.EmployeeId)
            .ToDictionary(g => g.Key, g => (
                g.Count(e => !e.IsVoided && !file.ContainsKey(e.Id)),
                g.Count(e => file.TryGetValue(e.Id, out var voided) && voided != e.IsVoided)));

    /// <summary>
    /// Yaqin juftlar tirik voqealar orasida (bekor qilinganlar hisoblanmaydi), ≤ <see cref="NearMinutes"/> daqiqa, boshqa Id, vaqt tartibida
    /// qo'shni (3 ta ketma-ket — 2 juft); chegaradagi juft (biri oy ichida) ham. <paramref name="sameType"/>: H1 — bir xodim, bir tur (merge
    /// faqat aniq (xodim, tur, tick) bo'yicha birlashtiradi, import-legacy — Id bo'yicha); aks holda M4 — bir xodim, turi boshqa.
    /// </summary>
    private static List<Pair> NearPairs(List<Event> events, DateTimeOffset start, DateTimeOffset end, bool sameType)
    {
        bool InMonth(Event e) => e.At >= start && e.At < end;
        var result = new List<Pair>();
        foreach (var timeline in events.Where(e => !e.IsVoided).GroupBy(e => (e.EmployeeId, Type: sameType ? e.Type : default(AttendanceType))))
        {
            var ordered = timeline.OrderBy(e => e.At).ThenBy(e => e.Id).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                var (a, b) = (ordered[i - 1], ordered[i]);
                if ((a.Type == b.Type) == sameType && b.At - a.At <= Near && (InMonth(a) || InMonth(b)))
                    result.Add(new Pair(a, b));
            }
        }
        return result;
    }

    private static string ByTabel(List<Pair> pairs, Dictionary<Guid, int> tabelOf) =>
        string.Join(", ", pairs.GroupBy(d => d.EmployeeId)
            .Select(g => (Tabel: tabelOf.GetValueOrDefault(g.Key), Employee: g.Key, Count: g.Count()))
            .OrderBy(x => x.Tabel).ThenBy(x => x.Employee)
            .Select(x => x.Tabel > 0 ? $"{x.Tabel} ({x.Count})" : $"xodim {x.Employee} ({x.Count})"));

    /// <summary>
    /// Qurilma Id → manba TURI (nomi o'qilmaydi): Devices — terminal qatori (<see cref="TerminalDevices.TokenPrefix"/>) yoki telefon;
    /// Devices'da yo'q, Terminals'da bor — terminal. Ikkalasida ham yo'q — <c>qurilma</c> (<see cref="SourceOf"/>).
    /// </summary>
    private static async Task<Dictionary<Guid, string>> SourcesAsync(ServerDb db, Guid installation)
    {
        var sources = await db.Devices.AsNoTracking().Where(d => d.InstallationId == installation)
            .Select(d => new { d.Id, Terminal = d.TokenHash.StartsWith(TerminalDevices.TokenPrefix) })
            .ToDictionaryAsync(d => d.Id, d => d.Terminal ? "terminal" : "telefon");
        foreach (var id in await db.Terminals.AsNoTracking().Where(t => t.InstallationId == installation && t.DeviceId != null)
                     .Select(t => t.DeviceId!.Value).ToListAsync())
            sources.TryAdd(id, "terminal");
        return sources;
    }

    private static string SourceOf(Event e, Dictionary<Guid, string> sources) =>
        e.DeviceId is not { } device ? "qo'lda" : sources.GetValueOrDefault(device, "qurilma");

    /// <summary>Juftning bir tomoni: ko'rsatiladigan vaqt (kuni juft kunidan boshqa bo'lsa — sana bilan), fayldami, manba turi.</summary>
    private sealed record Side(string Stamp, bool InFile, string Source)
    {
        public override string ToString() => $"{Stamp} ({(InFile ? "fayl" : "merge")}, {Source})";
    }

    /// <summary>
    /// Juftlar qatorma-qator, tabel va vaqt tartibida: <c>tabel N · sana · Keldi · vaqt (fayl, qo'lda) ↔ vaqt (merge, telefon) → bekor: vaqt</c>.
    /// Turi boshqa juftda tur — <c>Keldi ↔ Ketdi</c>. <paramref name="mark"/> — qaysi nusxa bekor qilinadi (<see cref="Mark"/>).
    /// </summary>
    private static IEnumerable<string> PairLines(List<Pair> pairs, Dictionary<Guid, int> tabelOf, Dictionary<Guid, bool> file,
        Dictionary<Guid, string> sources, TimeZoneInfo zone, bool mark) =>
        pairs.Select(p => (Pair: p, Tabel: tabelOf.GetValueOrDefault(p.EmployeeId)))
            .OrderBy(x => x.Tabel).ThenBy(x => x.Pair.EmployeeId).ThenBy(x => x.Pair.A.At).ThenBy(x => x.Pair.B.At)
            .Select(x =>
            {
                var (p, tabel) = x;
                var (localA, localB) = (TimeZoneInfo.ConvertTime(p.A.At, zone), TimeZoneInfo.ConvertTime(p.B.At, zone));
                var day = DateOnly.FromDateTime(localA.DateTime);
                Side SideOf(Event e, DateTimeOffset local) => new(
                    (DateOnly.FromDateTime(local.DateTime) == day ? "" : local.ToString("yyyy-MM-dd ", CultureInfo.InvariantCulture))
                    + local.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    file.ContainsKey(e.Id), SourceOf(e, sources));
                var (a, b) = (SideOf(p.A, localA), SideOf(p.B, localB));
                var type = p.A.Type == p.B.Type ? TypeName(p.A.Type) : $"{TypeName(p.A.Type)} ↔ {TypeName(p.B.Type)}";
                return $"{(tabel > 0 ? $"tabel {tabel}" : $"tabelsiz (xodim {p.EmployeeId})")} · {day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} · {type} · {a} ↔ {b}"
                       + (mark ? " → bekor: " + Mark(a, b) : "");
            });

    /// <summary>
    /// Qaysi nusxa bekor qilinadi (runbook §1.7 (4): merge nusxasi, noutbuk nusxasi qoladi). Ikkalasi fayl yoki ikkalasi merge — farqi yo'q;
    /// vaqt (soniyagacha) va manba turi bir xil — Davomat'da ajratib bo'lmaydi, natija bir xil. Vaqt bir xil, manba boshqa — vaqt va manba.
    /// </summary>
    private static string Mark(Side a, Side b)
    {
        if (a.Stamp == b.Stamp && a.Source == b.Source)
            return "istalgan bittasi (vaqt va manba bir xil)";
        if (a.InFile == b.InFile)
            return $"istalgan bittasi (ikkalasi {(a.InFile ? "fayl" : "merge")})";
        var merge = a.InFile ? b : a;
        return a.Stamp == b.Stamp ? $"{merge.Stamp} ({merge.Source})" : merge.Stamp;
    }

    private static string TypeName(AttendanceType type) => type == AttendanceType.In ? "Keldi" : "Ketdi";

    private sealed class BadFile(string message) : Exception(message);

    private static async Task<FileMonth> ReadFileAsync(string path, Domain.MonthKey month)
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
        var events = new Dictionary<Guid, bool>();
        foreach (var e in Table<Domain.AttendanceEvent>("AttendanceEvents"))
            events[e.Id] = e.IsVoided;
        var tabel = Table<Domain.Employee>("Employees").ToDictionary(e => e.Id, e => e.TabelNo);
        if (Table<Domain.PayrollPeriod>("Periods").FirstOrDefault(p => p.Year == month.Year && p.Month == month.Month) is not { } period)
            return new FileMonth([], events);
        return new FileMonth(Table<Domain.PayrollLine>("Lines").Where(l => l.PeriodId == period.Id)
            .Select(l => new Row(l.EmployeeId, tabel.GetValueOrDefault(l.EmployeeId), l.IsSchedule, l.Total, l.WorkedMinutes, l.DaysWorked, l.DailyRate))
            .ToList(), events);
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
