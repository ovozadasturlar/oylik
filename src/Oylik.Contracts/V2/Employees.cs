namespace Oylik.Contracts.V2;

// ---------- Xodimlar, tarmoqlar, jadvallar, sozlamalar (docs/api-v2.md §4; TZ §3.1, §3.9, §4.3, §5.4, §5.6, §5.10) ----------

public sealed record EmployeeV2Dto(
    Guid Id,
    string FullName,
    string? TabelNo,
    string? Note,
    bool IsActive,
    Guid? BranchId,
    CalcMode CalcMode,
    long MonthlySalary,
    long DailyRate,
    Guid? ScheduleId,
    DateOnly? ScheduleFrom,
    bool HasFace,
    /// <summary>Tarixi bor (yopiq oyda qatori/voqeasi) — o'chirilmaydi, faqat nofaol (TZ 5.4).</summary>
    bool HasHistory,
    DateTimeOffset UpdatedAt,
    string RowVersion,
    /// <summary>R1: kunlik stavka qo'lda berilgan; PATCH DailyRate=0 → avtoga qaytadi.</summary>
    bool DailyRateIsManual = false,
    /// <summary>H13.7: xodimning o'z ortiqcha ish siyosati; null — Sozlamalardagi umumiy siyosat.</summary>
    EmployeeOvertimeDto? Overtime = null);

/// <summary>
/// H13.7: xodim bo'yicha ortiqcha ish. <see cref="OvertimeMode.Coefficient"/> — <paramref name="Coefficient"/> (0 &lt; k ≤ <see cref="ApiV2.MaxOvertimeCoefficient"/>);
/// <see cref="OvertimeMode.HourlyRate"/> — <paramref name="HourlyRate"/> so'm/soat (0..<see cref="ApiV2.MaxMoney"/>); None — to'lanmaydi.
/// </summary>
public sealed record EmployeeOvertimeDto(OvertimeMode Mode, decimal? Coefficient = null, long? HourlyRate = null);

public sealed record CreateEmployeeRequest(
    string FullName,
    string? Note = null,
    Guid? BranchId = null,
    CalcMode CalcMode = CalcMode.Daily,
    long MonthlySalary = 0,
    long DailyRate = 0,
    /// <summary>Bo'sh — server o'rnatma/sayt diapazonidan beradi.</summary>
    string? TabelNo = null);

public sealed record UpdateEmployeeRequest(
    string? FullName = null,
    string? Note = null,
    Guid? BranchId = null,
    bool? IsActive = null,
    CalcMode? CalcMode = null,
    long? MonthlySalary = null,
    long? DailyRate = null,
    string? TabelNo = null,
    string RowVersion = "",
    /// <summary>H13.7: berilsa — xodimning o'z siyosati o'rnatiladi.</summary>
    EmployeeOvertimeDto? Overtime = null,
    /// <summary>true — xodim siyosati olib tashlanadi (Sozlamalardagi umumiyga qaytadi); <paramref name="Overtime"/> bilan birga berilmaydi.</summary>
    bool ClearOvertime = false);

public sealed record BranchDto(Guid Id, string Name, int SortOrder, string RowVersion);

public sealed record CreateBranchRequest(string Name);

public sealed record UpdateBranchRequest(string? Name = null, int? SortOrder = null, string RowVersion = "");

/// <summary>H1: Weekly — hafta kunlari; Cycle — WorkDays ish / OffDays dam.</summary>
public enum ScheduleKind
{
    Weekly = 0,
    Cycle = 1,
}

/// <summary><paramref name="Start"/> — "HH:mm"; <paramref name="WeekDays"/> — 1..7 (Du=1) ro'yxati (Weekly).</summary>
public sealed record ScheduleDto(
    Guid Id,
    string Name,
    ScheduleKind Kind,
    string Start,
    int DurationMinutes,
    int BreakMinutes,
    IReadOnlyList<int> WeekDays,
    int WorkDays,
    int OffDays,
    bool InUse,
    string RowVersion);

public sealed record SaveScheduleRequest(
    string Name,
    ScheduleKind Kind,
    string Start,
    int DurationMinutes,
    int BreakMinutes,
    IReadOnlyList<int>? WeekDays = null,
    int WorkDays = 0,
    int OffDays = 0,
    string RowVersion = "");

/// <summary>H9: biriktirish shu sanadan; navbatli jadvalda <paramref name="FirstWorkDay"/>. <paramref name="ScheduleId"/> null — jadvaldan chiqarish.</summary>
public sealed record AssignScheduleRequest(Guid? ScheduleId, DateOnly FromDate, DateOnly? FirstWorkDay = null);

/// <summary>Kun menyusi (TZ 8, H8): dam / boshqa smena / sababli (to'lanadigan yoki yo'q).</summary>
public enum DayOverrideKind
{
    Off = 0,
    Shift = 1,
    Excused = 2,
}

/// <summary>
/// <paramref name="BreakMinutes"/> (Shift) — o'sha kungi tanaffus; null — jadval shablonidagi tanaffus (TZ H13.3), 0 — tanaffussiz.
/// </summary>
public sealed record DayOverrideRequest(DayOverrideKind Kind, bool Paid = false, string? Start = null, int? DurationMinutes = null, string? Note = null, int? BreakMinutes = null);

public enum OvertimeMode
{
    None = 0,
    Coefficient = 1,
    HourlyRate = 2,
}

/// <summary>Hisob siyosati (TZ 5.6, H5–H7): kechikishga ruxsat, ortiqcha ish.</summary>
/// <summary>H12: kun yakunida reja bajarilishi foizi — yashil (≥ <paramref name="GreenPercent"/>) va sariq (≥ <paramref name="YellowPercent"/>) chegaralari.</summary>
public sealed record SettingsPolicyDto(int GraceMinutes, OvertimeMode OvertimeMode, decimal? OvertimeCoefficient = null, long? OvertimeHourlyRate = null, int? GreenPercent = null, int? YellowPercent = null,
    /// <summary>H12: smena boshidan shuncha daqiqa o'tsa va Keldi bo'lmasa — «Kelmagan» (Bugun paneli, ism rangi).</summary>
    int? AbsentAfterMinutes = null);

public sealed record SettingsDto(
    string CompanyName,
    int DaysInMonth,
    int HoursPerDay,
    bool QuickEntry,
    SettingsPolicyDto Policy,
    string RowVersion);

public sealed record UpdateSettingsRequest(
    string? CompanyName = null,
    int? DaysInMonth = null,
    int? HoursPerDay = null,
    bool? QuickEntry = null,
    SettingsPolicyDto? Policy = null,
    string RowVersion = "");
