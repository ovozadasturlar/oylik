using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server;

/// <summary>
/// B4 (4b-C): <c>admin merge-installation --from &lt;A&gt; --to &lt;B&gt;</c> — xato ro'yxatdan o'tgan ikkinchi o'rnatmani (A) haqiqiysiga (B)
/// qo'shish (TZ §6.2, docs/otkazish-b.md §1.5). Xodimlar TABEL bo'yicha moslanadi; avval <c>--dry-run</c> hisobot va «iz», keyin
/// haqiqiy — o'sha buyruq <c>--expect &lt;iz&gt;</c> bilan, texnik xizmat rejimida, BITTA tranzaksiyada:
/// <list type="bullet">
/// <item>A ning <c>--events-since</c> dan keyingi voqealari B ga (B xodimiga, yangi Seq bilan, DeviceId saqlanadi); B da bor takror
/// (xodim, tur, vaqt bir xil — B da bekor qilingani ham: o'sha tanish, buxgalter qarori ustun) o'tkaziladi va A da qoladi; oldingilari
/// A da qoladi. Hisobotda (tabel bo'yicha soni, to'xtatmaydi): «yaqin takror» — ko'chadigan tirik A voqeasi B dagi shu turdagi tirik
/// voqeaga ≤ 2 daqiqa yaqin (aniq vaqt emas); «yaqin, turi boshqa» — boshqa turdagisiga (almashinuvchi terminal: bir tanish A da In,
/// B da Out); «B da bekor qilingan, A da tirik» — aniq vaqtdagi takror B da bekor qilingan;</item>
/// <item>terminal tanishlari (dedup) B ga — agent B ga kursor saqlab ulanganda takror yubormaydi;</item>
/// <item>yuzlar (B xodimida yuz bo'lmasa), terminal qurilmalari, Terminals va holatlar B ga; telefonlar (Devices) B ga TOKEN BILAN —
/// qayta juftlashsiz ishlaydi; A xodim Id'lari uchun <see cref="EmployeeAlias"/>; B xodimlari telefonga qayta beriladi (UpdatedAt);</item>
/// <item>A ning hamma kalitlari bekor (sessiyalar yopiladi), ochiq ulanish/juftlash kodlari tugaydi; A o'chirilmaydi; audit ikkalasiga.</item>
/// </list>
/// Chiqishda xodim ISMI YO'Q — faqat tabel, «ism mos: ha/yo'q», sonlar va Id'lar.
/// </summary>
public static class InstallationMerge
{
    public const string Usage =
        "merge-installation --from <A> --to <B> [--events-since yyyy-MM-dd] [--dry-run] [--expect <iz>] [--allow-name-mismatch <tabel,…>]";

    public sealed record Options(Guid From, Guid To, DateOnly? EventsSince, bool DryRun, string? Expect, IReadOnlySet<string> AllowNameMismatch);

    /// <summary>Argumentlar (2-indeksdan). Xato bo'lsa — sababi (Usage ko'rsatiladi).</summary>
    public static (Options? Options, string? Error) Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var dryRun = false;
        for (var i = 2; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--dry-run")
            {
                dryRun = true;
                continue;
            }
            if (!name.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length || name[2..] is not ("from" or "to" or "events-since" or "expect" or "allow-name-mismatch"))
                return (null, $"Noto'g'ri argument: {name}");
            values[name[2..]] = args[++i];
        }
        if (!values.TryGetValue("from", out var fromText) || !Guid.TryParse(fromText, out var from)
            || !values.TryGetValue("to", out var toText) || !Guid.TryParse(toText, out var to))
            return (null, "--from <A> va --to <B> (o'rnatma Id) kerak.");
        if (from == to)
            return (null, "--from va --to bir xil.");
        DateOnly? since = null;
        if (values.TryGetValue("events-since", out var sinceText))
        {
            if (!DateOnly.TryParseExact(sinceText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return (null, "--events-since yyyy-MM-dd ko'rinishida.");
            since = d;
        }
        var allow = values.TryGetValue("allow-name-mismatch", out var list)
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(TabelKey).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (!dryRun && !values.ContainsKey("expect"))
            return (null, "Haqiqiy birlashtirish --expect <iz> siz ishlamaydi: avval --dry-run, hisobotdagi izni bering.");
        return (new Options(from, to, since, dryRun, values.GetValueOrDefault("expect"), allow), null);
    }

    /// <summary>Tabel kaliti: bo'shliqsiz; faqat raqam bo'lsa — boshidagi nollarsiz (terminal «00007» = desktop 7).</summary>
    public static string TabelKey(string tabel)
    {
        var t = tabel.Trim();
        if (t.Length > 0 && t.All(char.IsAsciiDigit))
        {
            t = t.TrimStart('0');
            return t.Length == 0 ? "0" : t;
        }
        return t;
    }

    private static string NameKey(string name) => string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool SameName(string a, string b) => Domain.NameComparer.Instance.Equals(NameKey(a), NameKey(b));

    // ---------- Tahlil ----------

    private sealed class Row
    {
        public required string Tabel { get; init; }
        public List<EmployeeSnapshot> FromA { get; } = [];
        public List<EmployeeSnapshot> InB { get; } = [];
        public SortedDictionary<DateOnly, int> Days { get; } = [];
        public int Duplicates { get; set; }
        public int NearDuplicates { get; set; }
        public int NearOtherType { get; set; }
        public int VoidedInB { get; set; }
        public int Faces { get; set; }
        public int FacesKept { get; set; }
        public bool Needed { get; set; }
        public bool? NameMatch { get; set; }
        public string? Blocker { get; set; }
    }

    private sealed class Plan
    {
        public required Options Options { get; init; }
        public required string Fingerprint { get; init; }
        public List<Row> Rows { get; } = [];
        public int Untabeled { get; set; }
        public int UntabeledNeeded { get; set; }
        public List<string> Blockers { get; } = [];
        public List<(AttendanceEvent Event, Guid Target)> Move { get; } = [];
        public List<(AttendanceEvent Event, Guid Existing)> Duplicates { get; } = [];
        public int NearDuplicates { get; set; }
        public int NearOtherType { get; set; }
        public int VoidedInB { get; set; }
        public int BeforeSince { get; set; }
        public List<(EmployeeFace Face, Guid Target)> Faces { get; } = [];
        public int FacesKept { get; set; }
        public List<Device> Phones { get; } = [];
        public List<Device> TerminalDevices { get; } = [];
        public int TerminalDevicesInB { get; set; }
        public List<Terminal> Terminals { get; } = [];
        public List<TerminalStatusRecord> Statuses { get; } = [];
        public List<TerminalTap> Taps { get; } = [];
        public int TapsInB { get; set; }
        public List<(Guid Alias, Guid Target)> Aliases { get; } = [];
        public List<ApiKey> Keys { get; } = [];
    }

    private static async Task<Plan> AnalyzeAsync(ServerDb db, Options o, TimeZoneInfo zone)
    {
        var aEvents = await db.Events.AsNoTracking().Where(e => e.InstallationId == o.From).ToListAsync();
        var bCount = await db.Events.CountAsync(e => e.InstallationId == o.To);
        var plan = new Plan
        {
            Options = o,
            Fingerprint = string.Create(CultureInfo.InvariantCulture, $"{aEvents.Count}-{(aEvents.Count == 0 ? 0 : aEvents.Max(e => e.Seq))}-{bCount}"),
        };
        DateTimeOffset? sinceUtc = o.EventsSince is { } sinceDate
            ? new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(sinceDate.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero)
            : null;
        var inRange = aEvents.Where(e => sinceUtc is null || e.OccurredAtUtc >= sinceUtc).OrderBy(e => e.Seq).ToList();
        plan.BeforeSince = aEvents.Count - inRange.Count;

        // Xodimlar (v1 nusxa — telefon, agent va voqealar shu Id'lar bilan)
        var aStaff = await db.Employees.AsNoTracking().Where(e => e.InstallationId == o.From).ToListAsync();
        var bStaff = await db.Employees.AsNoTracking().Where(e => e.InstallationId == o.To).ToListAsync();
        var aFaces = await db.EmployeeFaces.AsNoTracking().Where(f => f.InstallationId == o.From).ToListAsync();
        var bFaced = (await db.EmployeeFaces.AsNoTracking().Where(f => f.InstallationId == o.To).Select(f => f.EmployeeId).ToListAsync()).ToHashSet();
        var eventsOf = inRange.GroupBy(e => e.EmployeeId).ToDictionary(g => g.Key, g => g.ToList());
        var facedA = aFaces.Select(f => f.EmployeeId).ToHashSet();
        bool Needed(EmployeeSnapshot e) => e.IsActive || eventsOf.ContainsKey(e.EmployeeId) || facedA.Contains(e.EmployeeId);

        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var e in aStaff)
        {
            if (string.IsNullOrWhiteSpace(e.TabelNo))
            {
                plan.Untabeled++;
                if (Needed(e))
                    plan.UntabeledNeeded++;
                continue;
            }
            var key = TabelKey(e.TabelNo);
            if (!rows.TryGetValue(key, out var row))
                rows[key] = row = new Row { Tabel = key };
            row.FromA.Add(e);
            row.Needed |= Needed(e);
        }
        foreach (var e in bStaff.Where(e => !string.IsNullOrWhiteSpace(e.TabelNo)))
            if (rows.TryGetValue(TabelKey(e.TabelNo!), out var row))
                row.InB.Add(e);

        var target = new Dictionary<Guid, Guid>(); // A xodim → B xodim
        foreach (var row in rows.Values.OrderBy(r => r.Tabel.Length).ThenBy(r => r.Tabel, StringComparer.Ordinal))
        {
            plan.Rows.Add(row);
            if (row.InB.Count == 0)
            {
                if (row.Needed)
                    row.Blocker = "B da yo'q";
                continue;
            }
            if (row.InB.Count > 1)
            {
                row.Blocker = $"B da {row.InB.Count} ta xodimda bir xil tabel";
                continue;
            }
            var b = row.InB[0];
            row.NameMatch = row.FromA.All(a => SameName(a.FullName, b.FullName));
            if (row.NameMatch == false && !o.AllowNameMismatch.Contains(row.Tabel))
            {
                row.Blocker = "ism mos emas (--allow-name-mismatch bilan ongli ravishda)";
                continue;
            }
            foreach (var a in row.FromA)
                target[a.EmployeeId] = b.EmployeeId;
        }
        if (plan.UntabeledNeeded > 0)
            plan.Blockers.Add($"tabelsiz A xodimlari: {plan.UntabeledNeeded} (faol, voqeasi yoki yuzi bor) — B ga moslab bo'lmaydi");
        foreach (var row in plan.Rows.Where(r => r.Blocker is not null))
            plan.Blockers.Add($"tabel {row.Tabel}: {row.Blocker}");
        var known = aStaff.Select(e => e.EmployeeId).ToHashSet();
        var orphan = inRange.Count(e => !known.Contains(e.EmployeeId));
        if (orphan > 0)
            plan.Blockers.Add($"A da xodim nusxasi yo'q voqealar: {orphan}");

        // Voqealar: B dagi takror — (xodim, tur, vaqt) bir xil, B da BEKOR QILINGANI HAM: aniq o'sha tick — o'sha tanish (eski desktop va A
        // agenti ikkalasi yozgan), B dagi bekor qilish buxgalter qarori — A nusxasi ko'chsa xato tanish qaytib hisobga kirardi. Bir tick'da
        // tirik va bekor qilingani bo'lsa — tirigiga ishora (tanishlar EventId). Yaqinlik — faqat B ning tirik voqealari bilan.
        var targets = target.Values.Distinct().ToList();
        var bExisting = targets.Count == 0
            ? []
            : (await db.Events.AsNoTracking().Where(e => e.InstallationId == o.To && targets.Contains(e.EmployeeId))
                .Select(e => new { e.Id, e.EmployeeId, e.Type, e.OccurredAtUtc, e.IsVoided }).ToListAsync())
            .OrderBy(e => e.IsVoided).ToList();
        var existing = new Dictionary<(Guid, Contracts.AttendanceType, long), (Guid Id, bool Voided)>();
        foreach (var e in bExisting)
            existing.TryAdd((e.EmployeeId, e.Type, e.OccurredAtUtc.UtcTicks), (e.Id, e.IsVoided));
        var live = bExisting.Where(e => !e.IsVoided).GroupBy(e => (e.EmployeeId, e.Type))
            .ToDictionary(g => g.Key, g => g.Select(e => e.OccurredAtUtc.UtcTicks).Order().ToList());
        var rowOf = new Dictionary<Guid, Row>();
        foreach (var row in plan.Rows)
            foreach (var a in row.FromA)
                rowOf[a.EmployeeId] = row;
        foreach (var e in inRange)
        {
            if (!target.TryGetValue(e.EmployeeId, out var to))
                continue; // to'xtatuvchi sabab yuqorida (yoki ko'chadigan narsasi yo'q xodim emas)
            var row = rowOf[e.EmployeeId];
            if (existing.TryGetValue((to, e.Type, e.OccurredAtUtc.UtcTicks), out var dup))
            {
                plan.Duplicates.Add((e, dup.Id));
                row.Duplicates++;
                if (dup.Voided && !e.IsVoided)
                {
                    plan.VoidedInB++;
                    row.VoidedInB++;
                }
                continue;
            }
            plan.Move.Add((e, to));
            if (!e.IsVoided) // M3: bekor qilingan A voqeasi ko'chsa ham hisobga kirmaydi — yaqinlik sanalmaydi
            {
                var ticks = e.OccurredAtUtc.UtcTicks;
                if (NearLive(live, to, e.Type, ticks))
                {
                    plan.NearDuplicates++;
                    row.NearDuplicates++;
                }
                if (NearLive(live, to, e.Type == Contracts.AttendanceType.In ? Contracts.AttendanceType.Out : Contracts.AttendanceType.In, ticks))
                {
                    plan.NearOtherType++; // M4: almashinuvchi terminal — bir tanish A da In, B da Out (yoki aksincha)
                    row.NearOtherType++;
                }
            }
            var day = Domain.AttendanceRules.LocalDate(e.OccurredAtUtc, zone);
            row.Days[day] = row.Days.GetValueOrDefault(day) + 1;
        }

        // Yuzlar — B xodimida yuz bo'lmasa
        foreach (var f in aFaces)
        {
            if (!target.TryGetValue(f.EmployeeId, out var to))
                continue;
            var row = rowOf[f.EmployeeId];
            if (bFaced.Add(to))
            {
                plan.Faces.Add((f, to));
                row.Faces++;
            }
            else
            {
                plan.FacesKept++;
                row.FacesKept++;
            }
        }

        // Qurilmalar: telefonlar ko'chadi (token o'sha), terminal qatorlari B da ham bo'ladi (DeviceId seriyadan — o'rnatmaga bog'liq emas)
        var aDevices = await db.Devices.AsNoTracking().Where(d => d.InstallationId == o.From).ToListAsync();
        var bDeviceIds = (await db.Devices.AsNoTracking().Where(d => d.InstallationId == o.To).Select(d => d.Id).ToListAsync()).ToHashSet();
        foreach (var d in aDevices)
        {
            if (Server.TerminalDevices.IsTerminal(d))
            {
                if (bDeviceIds.Contains(d.Id))
                    plan.TerminalDevicesInB++;
                else
                    plan.TerminalDevices.Add(d);
            }
            else if (bDeviceIds.Contains(d.Id))
                plan.Blockers.Add($"telefon Id'si B da band: {d.Id}");
            else
                plan.Phones.Add(d);
        }
        var bSerials = (await db.Terminals.AsNoTracking().Where(t => t.InstallationId == o.To).Select(t => t.Serial).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        plan.Terminals.AddRange((await db.Terminals.AsNoTracking().Where(t => t.InstallationId == o.From).ToListAsync()).Where(t => !bSerials.Contains(t.Serial)));
        var bAgents = (await db.TerminalStatuses.AsNoTracking().Where(s => s.InstallationId == o.To).Select(s => s.AgentId).ToListAsync()).ToHashSet();
        plan.Statuses.AddRange((await db.TerminalStatuses.AsNoTracking().Where(s => s.InstallationId == o.From).ToListAsync()).Where(s => !bAgents.Contains(s.AgentId)));

        // Tanishlar (dedup kaliti: seriya, SerialNo, vaqt) — B da yo'qlari
        var bTaps = (await db.TerminalTaps.AsNoTracking().Where(t => t.InstallationId == o.To)
                .Select(t => new { t.TerminalSerial, t.SerialNo, t.OccurredAt }).ToListAsync())
            .Select(t => (t.TerminalSerial, t.SerialNo, t.OccurredAt.UtcTicks)).ToHashSet();
        foreach (var t in await db.TerminalTaps.AsNoTracking().Where(t => t.InstallationId == o.From).ToListAsync())
        {
            if (bTaps.Contains((t.TerminalSerial, t.SerialNo, t.OccurredAt.UtcTicks)))
                plan.TapsInB++;
            else
                plan.Taps.Add(t);
        }

        // Taxalluslar — faqat moslangan tabellar. M1: A va B da xodim Id'si bir xil (X → X) — taxallus kerak emas (telefon B xodimini o'zi
        // taniydi), aksincha GET employees X ni ikki marta (faol va «taxallus» nofaol) berib, telefonda xodim nofaol qolardi.
        var aliased = (await db.EmployeeAliases.AsNoTracking().Where(a => a.InstallationId == o.To).Select(a => a.AliasId).ToListAsync()).ToHashSet();
        plan.Aliases.AddRange(target.Where(t => t.Key != t.Value && !aliased.Contains(t.Key)).Select(t => (t.Key, t.Value)));

        plan.Keys.AddRange(await db.ApiKeys.AsNoTracking().Where(k => k.InstallationId == o.From && k.RevokedAt == null).ToListAsync());
        return plan;
    }

    /// <summary>
    /// H1(a): B xodimining <paramref name="type"/> turidagi TIRIK voqeasi ≤ <see cref="Domain.AttendanceRules.DuplicateTapWindow"/>
    /// yaqinda bor (shu tur bilan aniq vaqt — takror, bu yerga kelmaydi). Masalan telefon va terminal bir tanishni ikki o'rnatmaga
    /// yozgan — ko'chgach ikki «keldi».
    /// </summary>
    private static bool NearLive(Dictionary<(Guid, Contracts.AttendanceType), List<long>> live, Guid employee, Contracts.AttendanceType type, long ticks)
    {
        if (!live.TryGetValue((employee, type), out var sorted))
            return false;
        var i = sorted.BinarySearch(ticks);
        if (i < 0)
            i = ~i;
        var window = Domain.AttendanceRules.DuplicateTapWindow.Ticks;
        return (i < sorted.Count && sorted[i] - ticks <= window) || (i > 0 && ticks - sorted[i - 1] <= window);
    }

    // ---------- Hisobot ----------

    private static void Report(Plan plan, TextWriter output)
    {
        var o = plan.Options;
        output.WriteLine($"Birlashtirish{(o.DryRun ? " (dry-run — hech narsa o'zgarmaydi)" : "")}: A {o.From} → B {o.To}");
        output.WriteLine(o.EventsSince is { } s ? $"A voqealari: {s:yyyy-MM-dd} dan (oldingilari A da qoladi)" : "A voqealari: hammasi");
        output.WriteLine("Xodimlar (tabel bo'yicha):");
        foreach (var row in plan.Rows)
        {
            var name = row.NameMatch switch
            {
                true => "ha",
                false when o.AllowNameMismatch.Contains(row.Tabel) => "YO'Q (ruxsat berilgan)",
                false => "YO'Q",
                null => "—",
            };
            var events = row.Days.Count == 0
                ? "voqea 0"
                : $"voqea {row.Days.Values.Sum()} ({string.Join(", ", row.Days.Select(d => $"{d.Key:yyyy-MM-dd}: {d.Value}"))})";
            var line = $"  tabel {row.Tabel}: ism mos: {name} · {events}";
            if (row.Duplicates > 0)
                line += $" · takror {row.Duplicates}";
            if (row.Faces > 0 || row.FacesKept > 0)
                line += $" · yuz {(row.Faces > 0 ? "ko'chadi" : "B da bor")}";
            if (row.FromA.Count > 1)
                line += $" · A da {row.FromA.Count} xodim";
            if (row.Blocker is not null)
                line += $" — TO'XTASH: {row.Blocker}";
            else if (row.InB.Count == 0)
                line += " — B da yo'q (ko'chadigan narsasi yo'q, o'tkaziladi)";
            output.WriteLine(line);
        }
        if (plan.Untabeled > 0)
            output.WriteLine($"  tabelsiz A xodimlari: {plan.Untabeled} (ko'chadigan narsasi bor: {plan.UntabeledNeeded})");
        output.WriteLine($"Voqealar: ko'chadi {plan.Move.Count}, B da takror (A da qoladi) {plan.Duplicates.Count}, sanadan oldin (A da qoladi) {plan.BeforeSince}");
        var window = Domain.AttendanceRules.DuplicateTapWindow.TotalMinutes.ToString("0", CultureInfo.InvariantCulture);
        output.WriteLine(ByTabel($"Yaqin takror (≤{window} daq)", plan.NearDuplicates, plan.Rows, r => r.NearDuplicates));
        output.WriteLine(ByTabel($"Yaqin, turi boshqa (≤{window} daq)", plan.NearOtherType, plan.Rows, r => r.NearOtherType));
        output.WriteLine(ByTabel("B da bekor qilingan, A da tirik (aniq vaqt)", plan.VoidedInB, plan.Rows, r => r.VoidedInB));
        output.WriteLine($"Yuzlar: ko'chadi {plan.Faces.Count}, B da bor (o'tkaziladi) {plan.FacesKept}");
        output.WriteLine($"Qurilmalar: terminal {plan.TerminalDevices.Count + plan.TerminalDevicesInB} (B da yangi {plan.TerminalDevices.Count}), " +
                         $"terminallar ro'yxati {plan.Terminals.Count}, holat {plan.Statuses.Count}");
        output.WriteLine($"Telefonlar: {plan.Phones.Count} (token o'sha — qayta juftlash shart emas), alias: {plan.Aliases.Count}");
        output.WriteLine($"Terminal tanishlari (dedup): ko'chadi {plan.Taps.Count}, B da bor {plan.TapsInB}");
        output.WriteLine($"A kalitlari bekor qilinadi: desktop {plan.Keys.Count(k => k.Kind == Contracts.ClientKind.Desktop)}, agent {plan.Keys.Count(k => k.Kind == Contracts.ClientKind.Agent)}");
        output.WriteLine($"Iz: {plan.Fingerprint}");
        if (plan.Blockers.Count > 0)
        {
            output.WriteLine("TO'XTATILDI — sabablar:");
            foreach (var b in plan.Blockers)
                output.WriteLine($"  - {b}");
        }
        else if (o.DryRun)
            output.WriteLine($"Tayyor. Haqiqiy: o'sha buyruq --dry-run siz, --expect {plan.Fingerprint} bilan (texnik xizmat rejimida).");
    }

    /// <summary>«Sarlavha: N» yoki «Sarlavha: N — tabel 1 (2), 12 (1)» — ismsiz.</summary>
    private static string ByTabel(string title, int total, IEnumerable<Row> rows, Func<Row, int> count)
    {
        var line = $"{title}: {total}";
        return total == 0 ? line : line + " — tabel " + string.Join(", ", rows.Where(r => count(r) > 0).Select(r => $"{r.Tabel} ({count(r)})"));
    }

    // ---------- Bajarish ----------

    public static async Task<int> RunAsync(Options o, ServerDb db, TimeProvider clock, TimeZoneInfo zone, TextWriter output, string machine)
    {
        foreach (var id in new[] { o.From, o.To })
            if (!await db.Installations.AnyAsync(i => i.Id == id))
            {
                output.WriteLine($"O'rnatma topilmadi: {id}");
                return AdminCli.Failed;
            }

        if (o.DryRun)
        {
            var dry = await AnalyzeAsync(db, o, zone);
            Report(dry, output);
            return dry.Blockers.Count == 0 ? AdminCli.Ok : AdminCli.Failed;
        }

        if (await MaintenanceMode.ReadAsync(db) is null)
        {
            output.WriteLine("Texnik xizmat rejimi o'chiq — avval `admin maintenance on` (telefon/agent yozuvlari birlashtirish paytida kelmasin).");
            return AdminCli.Failed;
        }

        await using var tx = await db.Database.BeginTransactionAsync();
        var plan = await AnalyzeAsync(db, o, zone);
        Report(plan, output);
        if (plan.Blockers.Count > 0)
            return AdminCli.Failed;
        if (!string.Equals(plan.Fingerprint, o.Expect?.Trim(), StringComparison.Ordinal))
        {
            output.WriteLine($"TO'XTATILDI — iz mos emas: kutilgan {o.Expect}, hozir {plan.Fingerprint} (orada voqea qo'shilgan). Qayta --dry-run.");
            return AdminCli.Failed;
        }

        var now = clock.GetUtcNow();

        // 1. Voqealar — yangi Seq bloki (hisoblagich bitta UPDATE bilan; qayta ishlatilmaydi), tartib saqlanadi
        if (plan.Move.Count > 0)
        {
            var last = (await db.Database.SqlQueryRaw<long>(
                    "UPDATE \"Counters\" SET \"Value\" = \"Value\" + {0} WHERE \"Id\" = {1} RETURNING \"Value\" AS \"Value\"", plan.Move.Count, 1)
                .ToListAsync()).Single();
            var seq = last - plan.Move.Count;
            var ids = plan.Move.Select(m => m.Event.Id).ToList();
            var tracked = await db.Events.Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id);
            foreach (var (e, to) in plan.Move)
            {
                var row = tracked[e.Id];
                row.InstallationId = o.To;
                row.EmployeeId = to;
                row.Seq = ++seq;
            }
            await db.SaveChangesAsync();
        }

        // 2. Telefonlar — token (TokenHash unique) bilan: avval A dan olinadi, keyin B ga
        if (plan.Phones.Count > 0)
        {
            var phoneIds = plan.Phones.Select(p => p.Id).ToList();
            db.Devices.RemoveRange(await db.Devices.Where(d => d.InstallationId == o.From && phoneIds.Contains(d.Id)).ToListAsync());
            await db.SaveChangesAsync();
            foreach (var p in plan.Phones)
                db.Devices.Add(new Device
                {
                    Id = p.Id, InstallationId = o.To, Name = p.Name, TokenHash = p.TokenHash, PairedAt = p.PairedAt, LastSeenAt = p.LastSeenAt,
                    IsActive = p.IsActive, HardwareId = p.HardwareId, // 0.3.5: keyingi qayta bog'lash shu telefonni taniydi
                });
        }

        // 3. Terminal qurilmalari, terminallar, holatlar
        foreach (var d in plan.TerminalDevices)
            db.Devices.Add(new Device
            {
                Id = d.Id, InstallationId = o.To, Name = d.Name, TokenHash = Server.TerminalDevices.TokenHashOf(o.To, d.Id), PairedAt = d.PairedAt,
                LastSeenAt = d.LastSeenAt, IsActive = d.IsActive,
            });
        foreach (var t in plan.Terminals)
            db.Terminals.Add(new Terminal
            {
                InstallationId = o.To, Serial = t.Serial, Name = t.Name, Mode = t.Mode, Enabled = t.Enabled, OwnerAgentId = t.OwnerAgentId, Model = t.Model,
                Firmware = t.Firmware, LastIp = t.LastIp, DeviceId = t.DeviceId, Online = t.Online, LastSeenAt = t.LastSeenAt, LastError = t.LastError,
                UsersCount = t.UsersCount, FacesCount = t.FacesCount, ClockDriftSec = t.ClockDriftSec, StatusAt = t.StatusAt, UpdatedAt = now,
            });
        foreach (var s in plan.Statuses)
            db.TerminalStatuses.Add(new TerminalStatusRecord { InstallationId = o.To, AgentId = s.AgentId, Json = s.Json, ReportedAt = s.ReportedAt });

        // 4. Tanishlar: takror voqeaga ishora — B dagisiga
        var duplicateOf = plan.Duplicates.ToDictionary(d => d.Event.Id, d => d.Existing);
        foreach (var t in plan.Taps)
            db.TerminalTaps.Add(new TerminalTap
            {
                InstallationId = o.To, TerminalSerial = t.TerminalSerial, SerialNo = t.SerialNo, OccurredAt = t.OccurredAt, EmployeeNo = t.EmployeeNo,
                ButtonStatus = t.ButtonStatus, Result = t.Result, ReceivedAt = t.ReceivedAt,
                EventId = t.EventId is { } ev && duplicateOf.TryGetValue(ev, out var existing) ? existing : t.EventId,
            });

        // 5. Yuzlar, taxalluslar
        foreach (var (f, to) in plan.Faces)
            db.EmployeeFaces.Add(new EmployeeFace { InstallationId = o.To, EmployeeId = to, Jpeg = f.Jpeg, UpdatedAt = now });
        foreach (var (alias, to) in plan.Aliases)
            db.EmployeeAliases.Add(new EmployeeAlias { InstallationId = o.To, AliasId = alias, EmployeeId = to, SourceInstallationId = o.From, CreatedAt = now });
        await db.SaveChangesAsync();

        // 6. B xodimlari telefonga qayta beriladi (A dan kelgan telefon kursori B nusxalaridan yangiroq bo'lishi mumkin)
        await db.Employees.Where(e => e.InstallationId == o.To).ExecuteUpdateAsync(s => s.SetProperty(e => e.UpdatedAt, now));

        // 7. A: kalitlar bekor (sessiyalar yopiladi), ochiq kodlar tugaydi; o'rnatma o'chirilmaydi
        var revoked = await ApiKeyAuth.RevokeAsync(db, plan.Keys.Select(k => k.Id).ToList(), now);
        foreach (var c in await db.JoinCodes.Where(c => c.InstallationId == o.From && c.UsedAt == null && c.ExpiresAt > now).ToListAsync())
            c.ExpiresAt = now;
        foreach (var c in await db.PairingCodes.Where(c => c.InstallationId == o.From && c.UsedAt == null && c.ExpiresAt > now).ToListAsync())
            c.ExpiresAt = now;

        var summary = $"voqea {plan.Move.Count}, takror {plan.Duplicates.Count}, yuz {plan.Faces.Count}, telefon {plan.Phones.Count}, " +
                      $"terminal {plan.TerminalDevices.Count}, tanish {plan.Taps.Count}, alias {plan.Aliases.Count}, kalit {revoked.Count}; iz {plan.Fingerprint}";
        db.AuditLog.Add(Audit(o.From, o.To, "MergedInto", summary, now, machine));
        db.AuditLog.Add(Audit(o.To, o.From, "MergedFrom", summary, now, machine));
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        output.WriteLine($"Bajarildi: {summary}.");
        output.WriteLine("A o'rnatmasi o'chirilmadi (kalitlari bekor). Agentni B ga ulang (Agent kodi), desktoplar — B ga.");
        return AdminCli.Ok;
    }

    private static AuditRecord Audit(Guid installation, Guid other, string field, string summary, DateTimeOffset now, string machine) => new()
    {
        InstallationId = installation,
        At = now,
        Machine = machine,
        Entity = "Installation",
        EntityId = other,
        Field = field,
        NewValue = summary,
        Comment = "merge-installation (server operatori)",
    };
}
