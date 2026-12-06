using System.Security.Cryptography;
using System.Text;
using Oylik.Contracts;
using Oylik.Data.Terminal;

namespace Oylik.Data.Agent;

/// <summary>
/// Bosqich 8 §2: Keldi/Ketdi QARORI SERVERDA (rejim bo'yicha) — agent terminal voqeasini xom tanish (<see cref="ToTap"/>) qilib
/// yuboradi. Bu yerda: qurilma/voqea Id formulalari (eski desktop importi bilan bir xil — o'tish davri), tabel lug'ati, DTO
/// o'girishlar. Testlar: <c>AgentBridgeTests</c> (Core).
/// </summary>
public static class AgentAttendance
{
    /// <summary>
    /// Voqea Id: <c>hik-event:{DeviceId(seriya)}:{voqea SerialNo}</c> (MD5 → GUID) — eski desktop importi
    /// (PayrollService.Terminal, 16.11 build) bilan BIR XIL: eski agentdan o'tishda 30 kunlik tiklash importi o'sha voqealarni
    /// takrorlamaydi (server takrorni faqat Id bo'yicha rad etadi). Regression: <c>AgentBridgeTests</c>.
    /// </summary>
    public static Guid EventId(string terminalSerial, long serialNo) => DeterministicGuid($"hik-event:{DeviceId(terminalSerial)}:{serialNo}");

    /// <summary>Terminal qurilma Id (desktop bilan bir xil: <c>hik-terminal:{seriya}</c>) — voqea DeviceId.</summary>
    public static Guid DeviceId(string terminalSerial) => DeterministicGuid($"hik-terminal:{terminalSerial}");

    public static Guid DeterministicGuid(string key) => new(MD5.HashData(Encoding.UTF8.GetBytes(key)));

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

}
