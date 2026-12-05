using System.Text.Json;

namespace Oylik.Contracts.V2;

// ---------- Ko'chirish va boshqaruv (docs/api-v2.md §7) ----------

/// <summary>
/// <c>Oylik.exe --export-legacy &lt;oylik.db&gt;</c> chiqishi: jadval nomi → qatorlar (JSON massiv). Server jadval nomi bo'yicha
/// o'z sxemasiga yozadi, Id'lar saqlanadi. Faqat bo'sh o'rnatmaga (aks holda 409 INSTALLATION_NOT_EMPTY).
/// </summary>
public sealed record LegacyExportDto(int SchemaVersion, DateTimeOffset ExportedAt, string SourcePath, IReadOnlyDictionary<string, JsonElement> Tables);

public sealed record ImportLegacyResponse(IReadOnlyList<TableCountDto> Tables, IReadOnlyList<PeriodSumsDto> Sums, IReadOnlyList<string> Warnings);

public sealed record TableCountDto(string Name, int Rows);

/// <summary>Oy bo'yicha pul yig'indilari — eski baza bilan solishtirish uchun (reja §6.6).</summary>
public sealed record PeriodSumsDto(int Year, int Month, long Total, long Advance, long Remainder, decimal Days);

public sealed record AdminSummaryDto(
    Guid InstallationId,
    string Name,
    int Employees,
    int ActiveEmployees,
    int Events,
    int Periods,
    PeriodDto? OpenPeriod,
    int Users,
    int Terminals,
    int TerminalsOnline,
    DateTimeOffset? LastBackupAt,
    string SchemaVersion,
    int Protocol);

/// <summary>
/// POST /api/v2/admin/bootstrap — B1 dan oldingi o'rnatmalar (admin hisobi yo'q) yoki admin paroli unutilganda: ro'yxatdan o'tish
/// kaliti (server <c>.env</c>) + o'rnatma Id → <c>admin</c> hisobi yaratiladi yoki paroli tiklanadi (barcha sessiyalari yopiladi). Audit.
/// </summary>
public sealed record BootstrapAdminRequest(string RegistrationKey, Guid InstallationId);

public sealed record BootstrapAdminResponse(string Login, string Password, bool Created);
