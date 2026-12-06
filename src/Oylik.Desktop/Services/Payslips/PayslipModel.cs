using Oylik.Core.Domain;

namespace Oylik.Desktop.Services.Payslips;

/// <summary>
/// 5.11: hisob varaqasining bitta kun qatori (ikkala rejimda). <paramref name="Entries"/> — kirish-chiqishlar soni (ochiq In ham),
/// <paramref name="OutsideMinutes"/> — ketma-ket tugallangan juftliklar orasidagi vaqt (<see cref="AttendanceDay.OutsideMinutes"/>).
/// </summary>
public sealed record PayslipDay(
    DateOnly Date,
    string? Plan,
    DateTimeOffset? In,
    DateTimeOffset? Out,
    int WorkedMinutes,
    int LateMinutes,
    int EarlyLeaveMinutes,
    int OvertimeMinutes,
    long Pay,
    string? Note,
    bool IsCorrected,
    ExcusedKind? Excused,
    int Entries = 0,
    int OutsideMinutes = 0);

public sealed record PayslipAdvance(DateOnly Date, long Amount, AdvanceKind Kind, string? Note);

/// <summary>5.11: bitta xodimning oy bo'yicha hisob varaqasi — PDF shu ma'lumotdan chiziladi (testlanadi).</summary>
public sealed record PayslipModel
{
    public required string Company { get; init; }
    public required string? Branch { get; init; }
    public required string EmployeeName { get; init; }
    public required int TabelNo { get; init; }
    public required MonthKey Month { get; init; }
    public required bool IsFinal { get; init; }
    public required DateTimeOffset GeneratedAt { get; init; }
    public required PayMode Mode { get; init; }
    public required long MonthlySalary { get; init; }

    // Kunbay
    public long DailyRate { get; init; }
    public decimal DaysWorked { get; init; }
    public int DaysInMonth { get; init; }

    // Jadval bo'yicha
    public string? ScheduleName { get; init; }
    public string? ScheduleSummary { get; init; }
    public int PlannedDays { get; init; }
    public int PlannedMinutes { get; init; }
    public int WorkedMinutes { get; init; }
    public int LateMinutes { get; init; }
    public int EarlyLeaveMinutes { get; init; }
    public int OvertimeMinutes { get; init; }
    public decimal HourlyRate { get; init; }
    public int GraceMinutes { get; init; }
    public OvertimePolicy OvertimePolicy { get; init; }
    public decimal OvertimeValue { get; init; }
    public long BasePay { get; init; }
    public long OvertimePay { get; init; }

    public required IReadOnlyList<PayslipDay> Days { get; init; }

    /// <summary>Kunbay: kunlik summalar yig'indisi (davomat bo'yicha).</summary>
    public long DailyPaySum => Days.Sum(d => d.Pay);

    /// <summary>Kunbay: davomat bo'yicha Σ rasmiy Jamidan (R2: DaysWorked × DailyRate) farq qiladi — izoh chiqadi.</summary>
    public bool DailyPayMismatch => Mode == PayMode.Daily && Days.Count > 0 && DailyPaySum != Total;
    public required IReadOnlyList<PayslipAdvance> Advances { get; init; }
    public required long Total { get; init; }
    public required long AdvanceTotal { get; init; }
    public long Remainder => Total - AdvanceTotal;
    public long CarryOverDebt => Advances.Where(a => a.Kind == AdvanceKind.CarryOverDebt).Sum(a => a.Amount);

    /// <summary>H13.10: `OY-2026-10-0042`.</summary>
    public string DocumentNumber => $"OY-{Month.Year:0000}-{Month.Month:00}-{TabelNo:0000}";
}

/// <summary>Umumiy vedomost qatori (imzo ustuni bilan).</summary>
public sealed record PayrollSheetRow(int No, int TabelNo, string Name, PayMode Mode, string Measure, long Total, long Advance, long Remainder);

public sealed record PayrollSheetModel(string Company, string? Branch, MonthKey Month, bool IsFinal, DateTimeOffset GeneratedAt, IReadOnlyList<PayrollSheetRow> Rows)
{
    public long Total => Rows.Sum(r => r.Total);
    public long Advance => Rows.Sum(r => r.Advance);
    public long Remainder => Rows.Sum(r => r.Remainder);
    public string DocumentNumber => $"OY-{Month.Year:0000}-{Month.Month:00}-V";
}
