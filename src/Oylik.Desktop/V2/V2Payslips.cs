using System.Globalization;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services.Payslips;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;

namespace Oylik.Desktop.V2;

/// <summary>
/// B2.6 (c) / TZ 5.11: server <see cref="PaySheetDto"/> → mavjud PDF modeli (<see cref="PayslipModel"/>, <see cref="PayrollSheetModel"/>).
/// PDF chizish, chop etish, saqlash va Telegram — eski qobiqdagi bilan bir xil (PayslipPdf, PayslipPreviewWindow).
/// </summary>
public static class V2Payslips
{
    public static MonthKey Month(PaySheetDto sheet) => new(sheet.Period.Year, sheet.Period.Month);

    public static int TabelNo(string? tabelNo) => int.TryParse(tabelNo, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    public static PayslipModel Payslip(PaySheetDto sheet, PaySheetRowDto row, int daysInMonth, DateTimeOffset generatedAt)
    {
        var schedule = row.CalcMode == CalcMode.Schedule;
        var policy = sheet.Policy;
        var model = new PayslipModel
        {
            Company = sheet.CompanyName,
            Branch = row.BranchName,
            EmployeeName = row.FullName,
            TabelNo = TabelNo(row.TabelNo),
            Month = Month(sheet),
            IsFinal = sheet.Period.Status == PeriodStatus.Closed,
            GeneratedAt = generatedAt,
            Mode = schedule ? PayMode.Schedule : PayMode.Daily,
            MonthlySalary = row.MonthlySalary,
            DailyRate = row.DailyRate,
            DaysWorked = row.DaysWorked,
            DaysInMonth = daysInMonth,
            Days = row.Days.Select(d => new PayslipDay(d.Date, d.Planned, d.FirstIn, d.LastOut, d.WorkedMinutes,
                d.LateMinutes ?? 0, d.EarlyLeaveMinutes ?? 0, d.ExtraMinutes ?? 0, d.Amount, d.Note, d.Manual,
                d.Excused ? (d.ExcusedPaid == false ? ExcusedKind.Unpaid : ExcusedKind.Paid) : null, d.Pairs, d.OutsideMinutes)).ToList(),
            Advances = row.Advances.Select(a => new PayslipAdvance(a.Date, a.Amount, a.IsDebtCarry ? AdvanceKind.CarryOverDebt : AdvanceKind.Cash, a.Note)).ToList(),
            Total = row.Total,
            AdvanceTotal = row.AdvanceTotal,
        };
        if (!schedule)
            return model;
        return model with
        {
            ScheduleName = row.ScheduleName,
            PlannedDays = row.PlannedDays,
            PlannedMinutes = row.PlannedMinutes,
            WorkedMinutes = row.WorkedMinutes,
            LateMinutes = row.Days.Sum(d => d.LateMinutes ?? 0),
            EarlyLeaveMinutes = row.Days.Sum(d => d.EarlyLeaveMinutes ?? 0),
            OvertimeMinutes = row.Days.Sum(d => d.ExtraMinutes ?? 0),
            HourlyRate = row.HourlyRateExact ?? row.HourlyRate ?? 0,
            GraceMinutes = policy.GraceMinutes,
            OvertimePolicy = policy.OvertimeMode switch
            {
                OvertimeMode.Coefficient => OvertimePolicy.Multiplier,
                OvertimeMode.HourlyRate => OvertimePolicy.FixedPerHour,
                _ => OvertimePolicy.None,
            },
            OvertimeValue = policy.OvertimeMode switch
            {
                OvertimeMode.Coefficient => policy.OvertimeCoefficient ?? 0,
                OvertimeMode.HourlyRate => policy.OvertimeHourlyRate ?? 0,
                _ => 0,
            },
            BasePay = row.BasePay,
            OvertimePay = row.OvertimePay,
        };
    }

    /// <summary>Umumiy vedomost (imzo ustuni bilan) — berilgan (filtrlangan, tartiblangan) qatorlardan.</summary>
    public static PayrollSheetModel Sheet(PaySheetDto sheet, IEnumerable<PaySheetRowDto> rows, string? branch, DateTimeOffset generatedAt) =>
        new(sheet.CompanyName, branch, Month(sheet), sheet.Period.Status == PeriodStatus.Closed, generatedAt,
            rows.Select((r, i) => new PayrollSheetRow(i + 1, TabelNo(r.TabelNo), r.FullName,
                r.CalcMode == CalcMode.Schedule ? PayMode.Schedule : PayMode.Daily, Strings.PdfSheetMeasureV2(r), r.Total, r.AdvanceTotal, r.Remainder)).ToList());
}
