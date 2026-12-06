namespace Oylik.Contracts.V2;

// ---------- Oylik (docs/api-v2.md §3; TZ §3.2–3.4, §4.1, §5.2–5.5, §5.11) ----------

public enum PeriodStatus
{
    Open = 0,
    Closed = 1,
}

/// <summary><paramref name="Summary"/> — faqat GET /periods ro'yxatida (TZ 5.5 ustunlari: xodimlar, jami, avans, qoldiq); boshqa javoblarda null.</summary>
public sealed record PeriodDto(Guid Id, int Year, int Month, PeriodStatus Status, DateTimeOffset? ClosedAt, string RowVersion, PayrollSummaryDto? Summary = null);

public sealed record CreatePeriodRequest(int Year, int Month);

/// <summary>Yopish: «Tasdiqlash kerak» yoki ochiq kunlar bo'lsa server <see cref="ClosePeriodResponse.Warnings"/> qaytaradi; <paramref name="Force"/> — baribir yopish.</summary>
public sealed record ClosePeriodRequest(bool Force = false);

public sealed record ClosePeriodResponse(PeriodDto Period, IReadOnlyList<string> Warnings);

/// <summary>Oylik ekrani (TZ 5.2) — bir so'rovda hammasi. Summa/qoldiq serverda hisoblangan (R1–R11).</summary>
public sealed record PayrollPageDto(
    PeriodDto Period,
    IReadOnlyList<PayrollLineDto> Lines,
    PayrollSummaryDto Summary,
    IReadOnlyList<BranchDto> Branches,
    /// <summary>Oldingi/keyingi oy (navigatsiya ◀ ▶).</summary>
    PeriodDto? Previous = null,
    PeriodDto? Next = null);

public sealed record PayrollLineDto(
    Guid EmployeeId,
    string FullName,
    string? TabelNo,
    Guid? BranchId,
    bool IsActive,
    CalcMode CalcMode,
    long MonthlySalary,
    long DailyRate,
    decimal DaysWorked,
    long Total,
    long AdvanceTotal,
    long Remainder,
    /// <summary>R8: o'tgan oydan o'tgan qarz (avans sifatida ko'rinadi); 0 — yo'q.</summary>
    long DebtCarried,
    string? Note,
    /// <summary>A9 maslahat (kunbay): davomatdagi kelgan kunlar va soatlar; null — davomat yo'q.</summary>
    decimal? AttendanceDays,
    decimal? AttendanceHours,
    /// <summary>Jadval bo'yicha xodim: ishlangan daqiqalar (H4–H7) va soatlik stavka; kunbayda null.</summary>
    int? WorkedMinutes,
    long? HourlyRate,
    /// <summary>Jadvalli xodim bugun kelmagan (H12) — Oylik ekranida ism katagi belgisi.</summary>
    bool AbsentToday,
    string RowVersion,
    /// <summary>R1: kunlik stavka qo'lda berilgan (okladdan hisoblanmagan) — UI ko'k kursiv; faqat ochiq oyda. Avtoga qaytarish — xodim PATCH DailyRate=0 (qator PATCH 0 = qo'lda 0, R11).</summary>
    bool DailyRateIsManual = false);

public sealed record PayrollSummaryDto(int Employees, long TotalSalary, long TotalAdvance, long TotalRemainder, decimal TotalDays, int ClosedWarnings = 0);

/// <summary>Katak yozish (Enter/Tab). Faqat berilgan maydonlar; yopiq oy — 409 PERIOD_CLOSED. Oklad/stavka o'zgarishi xodim kartasiga ham o'tadi (TZ 5.2).</summary>
public sealed record UpdateLineRequest(
    decimal? DaysWorked = null,
    long? MonthlySalary = null,
    long? DailyRate = null,
    string? Note = null,
    Guid? BranchId = null,
    string RowVersion = "");

public sealed record LineUpdateResponse(PayrollLineDto Line, PayrollSummaryDto Summary);

/// <summary>A9: davomatdagi kelgan kunlarni Kun ustuniga ko'chirish (kunbay); bo'sh — barcha kunbay xodimlar.</summary>
public sealed record CopyAttendanceRequest(IReadOnlyList<Guid>? EmployeeIds = null);

public sealed record CopyAttendanceResponse(int Updated, IReadOnlyList<PayrollLineDto> Lines, PayrollSummaryDto Summary);

public sealed record AdvanceDto(Guid Id, Guid EmployeeId, DateOnly Date, long Amount, string? Note, bool IsDebtCarry, DateTimeOffset CreatedAt);

/// <summary>
/// <paramref name="Id"/> — klient beradigan idempotentlik kaliti (dialog ochilganda bir marta yaratiladi, qayta urinishda o'sha).
/// Server: shu Id li avans bor va maydonlari bir xil → o'shani qaytaradi (yangi yozmaydi); farqli → 409 ID_CONFLICT. null — eski klient.
/// Chegara: 0 &lt; Amount ≤ <see cref="ApiV2.MaxMoney"/>, Date — oy ichida.
/// </summary>
public sealed record CreateAdvanceRequest(Guid EmployeeId, DateOnly Date, long Amount, string? Note = null, Guid? Id = null);

// Hisob varaqasi / vedomost (TZ 5.11) — ma'lumot serverdan, PDF desktopda.

public sealed record PaySheetDto(PeriodDto Period, string CompanyName, SettingsPolicyDto Policy, IReadOnlyList<PaySheetRowDto> Rows);

public sealed record PaySheetRowDto(
    Guid EmployeeId,
    string FullName,
    string? TabelNo,
    string? BranchName,
    CalcMode CalcMode,
    long MonthlySalary,
    long DailyRate,
    long? HourlyRate,
    decimal DaysWorked,
    int WorkedMinutes,
    long Total,
    long AdvanceTotal,
    long DebtCarried,
    long Remainder,
    IReadOnlyList<AdvanceDto> Advances,
    IReadOnlyList<PaySheetDayDto> Days,
    /// <summary>Jadvalli xodim: jadval nomi, reja kunlari/daqiqalari, asosiy va ortiqcha ish to'lovi, aniq soatlik stavka (PDF «Shartlar» va formula izohi).</summary>
    string? ScheduleName = null,
    int PlannedDays = 0,
    int PlannedMinutes = 0,
    long BasePay = 0,
    long OvertimePay = 0,
    decimal? HourlyRateExact = null);

/// <summary>Kunlik jadval qatori (TZ 5.11 №3). Vaqtlar daqiqada; null — yo'q.</summary>
public sealed record PaySheetDayDto(
    DateOnly Date,
    string? Planned,
    DateTimeOffset? FirstIn,
    DateTimeOffset? LastOut,
    int Pairs,
    int OutsideMinutes,
    int WorkedMinutes,
    int? LateMinutes,
    int? EarlyLeaveMinutes,
    int? ExtraMinutes,
    string? Note,
    long Amount,
    bool Excused = false,
    bool Manual = false,
    /// <summary>Sababli kun to'lanadimi (Excused=true bo'lsa).</summary>
    bool? ExcusedPaid = null);

// Excel eksport/import (TZ 5.7–5.8) — fayl desktopda yasaladi/o'qiladi, tuzilma serverdan/serverga.

public sealed record ExportDto(PeriodDto Period, string CompanyName, IReadOnlyList<ExportRowDto> Rows);

/// <summary>Jadvalli (H13.9) qatorda eksportda D/E bo'sh, F = <paramref name="Total"/> (ishlangan soat × stavka izohi bilan).</summary>
public sealed record ExportRowDto(string FullName, string? TabelNo, string? BranchName, long MonthlySalary, long DailyRate, decimal DaysWorked, long AdvanceTotal, string? Note,
    CalcMode CalcMode = CalcMode.Daily, long Total = 0, long Remainder = 0, int WorkedMinutes = 0, long? HourlyRate = null);

/// <summary>
/// TZ 5.7: <paramref name="EmployeesOnly"/> — faqat xodimlar (oklad/stavka/tarmoq) yangilanadi, oy/qator/avans yozilmaydi.
/// Oddiy importda mavjud xodim KARTASI o'zgarmaydi (oklad/stavka faqat oy qatoriga yoziladi).
/// <paramref name="RequestId"/> — idempotentlik kaliti (import dialogi bir marta yaratadi): shu kalit bilan import bajarilgan bo'lsa server
/// avvalgi <see cref="ImportResponse"/> ni qaytaradi, qayta yozmaydi (javob yo'qolib qayta bosilsa avans ikki barobar bo'lmaydi).
/// </summary>
public sealed record ImportRequest(int Year, int Month, IReadOnlyList<ImportRowDto> Rows, bool EmployeesOnly = false, Guid? RequestId = null);

public sealed record ImportRowDto(string FullName, long MonthlySalary, long DailyRate, decimal DaysWorked, long Advance = 0, string? TabelNo = null, string? BranchName = null, string? Note = null);

public sealed record ImportResponse(int EmployeesCreated, int EmployeesUpdated, int LinesWritten, int Skipped, IReadOnlyList<string> Warnings);
