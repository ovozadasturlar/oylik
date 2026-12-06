namespace Oylik.Contracts.V2;

// ---------- Davomat (docs/api-v2.md §5; TZ §3.7, §4.2, §8). Qoidalar A1–A12 serverda, desktop natijani ko'rsatadi. ----------

/// <summary>Kun katagi holati (TZ 8, H12 ranglari).</summary>
public enum DayStatus
{
    None = 0,
    Full = 1,
    Partial = 2,
    Missing = 3,
    Off = 4,
    Excused = 5,
    OpenNoOut = 6,
    /// <summary>Hozir ichkarida (bugun, Keldi bor, Ketdi yo'q).</summary>
    Inside = 7,
    /// <summary>Jadvalli: kechikib kelgan (H12 sariq).</summary>
    Late = 8,
    /// <summary>Jadvalli: smena hali boshlanmagan (bugun).</summary>
    NotStarted = 9,
}

public sealed record AttendanceMonthDto(int Year, int Month, DateOnly From, DateOnly To, IReadOnlyList<AttendanceEmployeeDto> Employees);

public sealed record AttendanceEmployeeDto(
    Guid EmployeeId,
    string FullName,
    string? TabelNo,
    CalcMode CalcMode,
    Guid? BranchId,
    IReadOnlyList<AttendanceDayDto> Days,
    int AttendedDays,
    int TotalMinutes);

/// <summary><paramref name="ExcusedPaid"/> — sababli kun to'lanadimi (Status=Excused); <paramref name="HasOverride"/> — kunda istisno (dam/boshqa smena/sababli) bor.</summary>
public sealed record AttendanceDayDto(DateOnly Date, DayStatus Status, int WorkedMinutes, int? LateMinutes, string? Planned, bool HasManual, bool HasVoided, bool? ExcusedPaid = null, bool HasOverride = false);

/// <summary>Kun tafsiloti (TZ 8 s3–s4): voqealar manba nomi (eshik/telefon/qo'lda) bilan.</summary>
public sealed record DayDetailDto(Guid EmployeeId, DateOnly Date, IReadOnlyList<EventV2Dto> Events, IReadOnlyList<PairDto> Pairs, int WorkedMinutes);

public sealed record EventV2Dto(
    Guid Id,
    AttendanceType Type,
    DateTimeOffset OccurredAt,
    /// <summary>Manba: terminal eshik nomi, telefon nomi yoki «qo'lda».</summary>
    string Source,
    Guid? DeviceId,
    bool IsManual,
    string? Note,
    bool IsVoided,
    string? VoidReason,
    /// <summary>A12: ReceivedAt − OccurredAt > 10 daqiqa.</summary>
    bool ClockSkew);

public sealed record PairDto(DateTimeOffset In, DateTimeOffset? Out, int Minutes, bool Open);

/// <summary>Bugun paneli (TZ 8 s7, H12).</summary>
public sealed record TodayDto(DateTimeOffset AsOf, IReadOnlyList<TodayEmployeeDto> Inside, IReadOnlyList<TodayEmployeeDto> Left, IReadOnlyList<TodayEmployeeDto> Late, IReadOnlyList<TodayEmployeeDto> Absent);

public sealed record TodayEmployeeDto(Guid EmployeeId, string FullName, DateTimeOffset? Since, int? Minutes, string? Planned);

public enum PendingKind
{
    OpenNoOut = 1,
    OrphanOut = 2,
}

/// <summary>Tasdiqlash kerak (A2–A3): juftsiz voqea; <paramref name="SuggestedAt"/> — jadval smenasidan taklif (ixtiyoriy).</summary>
public sealed record PendingEventDto(EventV2Dto Event, Guid EmployeeId, string FullName, PendingKind Kind, DateTimeOffset? SuggestedAt);

/// <summary>
/// A11: qo'lda voqea (audit bilan). Yopiq oyga ham yoziladi (davomat), oylik hisobi H10 bo'yicha muzlagan.
/// <paramref name="Id"/> — klient idempotentlik kaliti (voqea Id'si bo'ladi): takror so'rov o'sha voqeani qaytaradi, farqli maydonlar → 409 ID_CONFLICT.
/// </summary>
public sealed record CreateManualEventRequest(Guid EmployeeId, AttendanceType Type, DateTimeOffset OccurredAt, string? Note = null, Guid? Id = null);

public sealed record AuditEntryDto(long Id, DateTimeOffset At, string? UserLogin, string? Machine, string Action, Guid? EmployeeId, string? Target, string? OldValue, string? NewValue);

public sealed record AuditPageDto(IReadOnlyList<AuditEntryDto> Items, string? Next);
