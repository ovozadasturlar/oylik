using System.Text.Json;

namespace Oylik.Contracts.V2;

// ---------- Ko'chirish va boshqaruv (docs/api-v2.md §7) ----------

/// <summary>
/// <c>Oylik.exe --export-legacy &lt;oylik.db&gt;</c> chiqishi: jadval nomi → qatorlar (JSON massiv). Server jadval nomi bo'yicha
/// o'z sxemasiga yozadi, Id'lar saqlanadi. Faqat bo'sh o'rnatmaga (aks holda 409 INSTALLATION_NOT_EMPTY).
/// </summary>
public sealed record LegacyExportDto(int SchemaVersion, DateTimeOffset ExportedAt, string SourcePath, IReadOnlyDictionary<string, JsonElement> Tables);

/// <summary>
/// <paramref name="Tables"/> va <paramref name="Sums"/> — commit'dan KEYIN bazadan qayta o'qilgan (shu o'rnatma, fayldagi Id'lar bo'yicha);
/// <paramref name="Expected"/> — fayldagi qatorlar soni. Farq bo'lsa (boshqa o'rnatmaga tegishli, yetim yoki manbasi yo'qolgan voqea ham)
/// server import'ni bekor qiladi: 409 IMPORT_MISMATCH (Detail — ro'yxat). Muvaffaqiyatli javob = tekshirilgan.
/// </summary>
public sealed record ImportLegacyResponse(IReadOnlyList<TableCountDto> Tables, IReadOnlyList<PeriodSumsDto> Sums, IReadOnlyList<string> Warnings, IReadOnlyList<TableCountDto>? Expected = null);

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

/// <summary>
/// GET /api/v2/admin/keys (Admin) — o'rnatmaning mashina kalitlari (desktop va agent). Kalitning o'zi hech qachon qaytarilmaydi.
/// <paramref name="IsCurrent"/> — so'rov shu kalit bilan kelgan.
/// </summary>
public sealed record ApiKeyDto(Guid Id, string Name, ClientKind Kind, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, bool IsRevoked, bool IsCurrent);
