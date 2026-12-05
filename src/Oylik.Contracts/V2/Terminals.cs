namespace Oylik.Contracts.V2;

// ---------- Terminallar va agent (docs/api-v2.md §6; docs/reja-agent-kopterminal.md). Sozlama — agentda (agent.json), server nusxasi ----------

/// <summary>Terminal rejimi (TZ 6.3): qaror serverda, rejimni agent beradi.</summary>
public enum TerminalMode
{
    /// <summary>Tugma bilan — xodim ekranda Kelish/Ketish tanlaydi.</summary>
    Button = 0,
    /// <summary>Avtomatik — xodimning oxirgi holatiga qarab (barcha manbalar).</summary>
    Auto = 1,
    /// <summary>Faqat kirish — har tanish Keldi.</summary>
    In = 2,
    /// <summary>Faqat chiqish — har tanish Ketdi.</summary>
    Out = 3,
}

/// <summary>PUT /api/v2/terminals (agent — to'liq ro'yxat; yozuvchi faqat agent). Nom ≤ <see cref="ApiV2.MaxTerminalNameLength"/>, agent ichida takrorlanmas.</summary>
public sealed record TerminalConfigDto(string Serial, string Name, TerminalMode Mode, bool Enabled, string? Model = null, string? Firmware = null, string? LastIp = null);

/// <summary>POST /api/v2/terminals/status (agent). <paramref name="DeviceId"/> — voqea qurilmasi (agent beradi, server formulani bilmaydi).</summary>
public sealed record TerminalStatusV2Dto(
    string Serial,
    bool Online,
    DateTimeOffset? LastSeenAt,
    string? LastError,
    int UsersCount,
    int FacesCount,
    int? ClockDriftSec,
    Guid DeviceId);

/// <summary>GET /api/v2/terminals (desktop — faqat o'qish): sozlama + holat + egasi.</summary>
public sealed record TerminalViewDto(TerminalConfigDto Config, TerminalStatusV2Dto? Status, Guid? OwnerAgentId, string? OwnerAgentName, DateTimeOffset? UpdatedAt);

/// <summary>Xom tanish (agent → server). Qaror (Keldi/Ketdi) serverda; idempotentlik <c>(installation, serial, serialNo, occurredAt)</c>.</summary>
public sealed record TapDto(string TerminalSerial, long SerialNo, DateTimeOffset OccurredAt, string EmployeeNo, string? ButtonStatus = null, bool FaceOk = true);

/// <summary><paramref name="Unknown"/> — serverda yo'q tabel (SerialNo ro'yxati); <paramref name="Skipped"/> — A10 takror.</summary>
public sealed record PostTapsResponse(IReadOnlyList<long> Accepted, IReadOnlyList<long> Duplicate, IReadOnlyList<long> Unknown, IReadOnlyList<long> Skipped);
