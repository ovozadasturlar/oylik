using System.Security.Cryptography;
using System.Text;
using Oylik.Contracts;
using Oylik.Data.Terminal;

namespace Oylik.Data.Agent;

/// <summary>
/// Bosqich 5 (6.1): Keldi/Ketdi qarori AGENTDA — terminal yonida, oflaynda ham to'g'ri (desktop endi terminal bilan
/// gaplashmaydi). Qoidalar: qo'lda rejimda terminal bergan status (checkIn/checkOut) yoziladi; avto rejimda almashinuv
/// (oxirgi voqea Ketdi/yo'q → Keldi, aks holda Ketdi); bir kelishdagi takror tanish (<see cref="SamePresenceWindow"/> ichida,
/// A10 bilan bir xil) o'tkazib yuboriladi — qo'lda rejimda faqat bir xil statusning takrori. Voqea Id deterministik — server
/// takrorni rad etadi. Testlar: <c>AgentBridgeTests</c> (Core).
/// </summary>
public static class AgentAttendance
{
    /// <summary>A10 bilan bir xil (2 daqiqa).</summary>
    public static readonly TimeSpan SamePresenceWindow = Api.DuplicateTapWindow;

    /// <summary>
    /// Voqea Id: <c>hik-event:{DeviceId(seriya)}:{voqea SerialNo}</c> (MD5 → GUID) — eski desktop importi
    /// (PayrollService.Terminal, 16.11 build) bilan BIR XIL: eski agentdan o'tishda 30 kunlik tiklash importi o'sha voqealarni
    /// takrorlamaydi (server takrorni faqat Id bo'yicha rad etadi). Regression: <c>AgentBridgeTests</c>.
    /// </summary>
    public static Guid EventId(string terminalSerial, long serialNo) => DeterministicGuid($"hik-event:{DeviceId(terminalSerial)}:{serialNo}");

    /// <summary>Terminal qurilma Id (desktop bilan bir xil: <c>hik-terminal:{seriya}</c>) — voqea DeviceId.</summary>
    public static Guid DeviceId(string terminalSerial) => DeterministicGuid($"hik-terminal:{terminalSerial}");

    public static Guid DeterministicGuid(string key) => new(MD5.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>Qaror natijasi: yangi voqealar + kursor (ko'rilgan eng katta SerialNo) + o'tkazib yuborilganlar (log uchun).</summary>
    public sealed record Decision(IReadOnlyList<AgentEvent> Events, long LastSerial, int UnknownTabel, int Duplicates);

    /// <summary>
    /// Terminal voqealarini (SerialNo tartibida) davomat voqealariga aylantiradi.
    /// </summary>
    /// <param name="afterSerial">Kursor — shundan kichik/teng voqealar o'tkaziladi.</param>
    /// <param name="byTabel">Tabel → xodim (faqat bir xil tabel bitta xodimda; takrorlar oldindan chiqarib tashlangan).</param>
    /// <param name="lastEvents">Har xodimning oxirgi voqeasi (shu qaror ichida yangilanadi).</param>
    /// <param name="forcedType">Bosqich 8: terminal rejimi «Faqat kirish/chiqish» — har tanish shu tur (tugma/almashinuv e'tiborsiz).</param>
    public static Decision Decide(string terminalSerial, IReadOnlyList<TerminalEvent> events, long afterSerial,
        IReadOnlyDictionary<int, AgentEmployee> byTabel, IDictionary<Guid, AgentEvent> lastEvents, DateTimeOffset now,
        AttendanceType? forcedType = null)
    {
        var result = new List<AgentEvent>();
        var maxSerial = afterSerial;
        var unknown = 0;
        var duplicates = 0;
        foreach (var ev in events.OrderBy(e => e.SerialNo))
        {
            if (ev.SerialNo > maxSerial)
                maxSerial = ev.SerialNo;
            if (ev.SerialNo <= afterSerial)
                continue;
            if (!int.TryParse(ev.EmployeeNo, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var tabel)
                || !byTabel.TryGetValue(tabel, out var employee))
            {
                unknown++; // terminalda bor, serverda yo'q xodim — import keyin yaratadi; voqea kursor bilan o'tadi
                continue;
            }

            lastEvents.TryGetValue(employee.Id, out var last);
            if (last is not null && last.OccurredAt > ev.Time)
                last = null; // vaqt orqaga (soat tuzatildi) — almashinuvni oxirgidan emas, Keldi'dan boshlaymiz

            var explicitType = forcedType ?? ev.AttendanceStatus switch
            {
                "checkIn" => (AttendanceType?)AttendanceType.In,
                "checkOut" => AttendanceType.Out,
                _ => null,
            };
            var type = explicitType ?? (last is null || last.Type == AttendanceType.Out ? AttendanceType.In : AttendanceType.Out);

            if (last is not null && ev.Time - last.OccurredAt < SamePresenceWindow && (explicitType is null || last.Type == type))
            {
                duplicates++;
                continue;
            }

            var e = new AgentEvent
            {
                Id = EventId(terminalSerial, ev.SerialNo),
                EmployeeId = employee.Id,
                TabelNo = tabel,
                Type = type,
                OccurredAt = ev.Time,
                TerminalSerialNo = ev.SerialNo,
                TerminalSerial = terminalSerial,
                CreatedAt = now,
            };
            result.Add(e);
            lastEvents[employee.Id] = e;
        }
        return new Decision(result, maxSerial, unknown, duplicates);
    }

    /// <summary>Keshdagi xodimlar → tabel lug'ati; takroriy tabel (ko'p-zavod to'qnashuvi) chiqarib tashlanadi (log uchun ro'yxat qaytadi).</summary>
    public static (Dictionary<int, AgentEmployee> ByTabel, List<int> DuplicateTabels) IndexByTabel(IEnumerable<AgentEmployee> employees)
    {
        var byTabel = new Dictionary<int, AgentEmployee>();
        var duplicates = new List<int>();
        foreach (var group in employees.Where(e => e.TabelNo > 0).GroupBy(e => e.TabelNo))
        {
            if (group.Count() == 1)
                byTabel[group.Key] = group.First();
            else
                duplicates.Add(group.Key);
        }
        return (byTabel, duplicates);
    }

    /// <param name="terminalSerial">Voqeada seriya yo'q bo'lsa (eski qator) — shu.</param>
    public static AttendanceEventDto ToDto(AgentEvent e, string terminalSerial) =>
        new(e.Id, e.EmployeeId, e.Type, e.OccurredAt, DeviceId(e.TerminalSerial is { Length: > 0 } own ? own : terminalSerial));

    /// <summary>Bosqich 8 §2: terminal voqeasi → xom tanish (qaror serverda). FaceOk — yuz tanish voqeasi (xodimsiz voqealar client'da tashlab yuborilgan).</summary>
    public static AgentTap ToTap(TerminalEvent ev, string terminalSerial, DateTimeOffset now) => new()
    {
        TerminalSerial = terminalSerial,
        SerialNo = ev.SerialNo,
        OccurredAt = ev.Time,
        EmployeeNo = ev.EmployeeNo.Trim(),
        ButtonStatus = string.IsNullOrWhiteSpace(ev.AttendanceStatus) ? null : ev.AttendanceStatus.Trim(),
        FaceOk = true,
        CreatedAt = now,
    };

    public static Oylik.Contracts.V2.TapDto ToTapDto(AgentTap t) => new(t.TerminalSerial, t.SerialNo, t.OccurredAt, t.EmployeeNo, t.ButtonStatus, t.FaceOk);

    /// <summary>agent.json rejimi → API v2 rejimi (qiymatlar bir xil tartibda: button, auto, in, out).</summary>
    public static Oylik.Contracts.V2.TerminalMode ToV2Mode(TerminalMode mode) => (Oylik.Contracts.V2.TerminalMode)(int)mode;

    /// <summary>PUT /api/v2/terminals uchun — faqat seriyasi ma'lum terminallar (server bo'sh seriyani rad etadi).</summary>
    public static List<Oylik.Contracts.V2.TerminalConfigDto> ToTerminalDtos(AgentConfig config, Func<string, TerminalInfo?>? infoOf = null) =>
        config.Terminals.Where(t => t.Serial.Length > 0).Select(t =>
        {
            var info = infoOf?.Invoke(t.Serial);
            return new Oylik.Contracts.V2.TerminalConfigDto(t.Serial, t.Name, ToV2Mode(t.Mode), t.Enabled, info?.Model, info?.Firmware, LastIpOf(t.Url));
        }).ToList();

    private static string? LastIpOf(string url) => Uri.TryCreate(HikTerminalClient.NormalizeUrl(url), UriKind.Absolute, out var u) ? u.Host : null;

    /// <summary>Rejim → majburiy tur: In/Out; Button/Auto — null (tugma yoki almashinuv).</summary>
    public static AttendanceType? ForcedType(TerminalMode mode) => mode switch
    {
        TerminalMode.In => AttendanceType.In,
        TerminalMode.Out => AttendanceType.Out,
        _ => null,
    };
}
