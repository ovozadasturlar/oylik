using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// TZ 5.11: hisob varaqasi ma'lumoti (desktop PayslipBuilder bilan bir xil mantiq; PDF desktopda chiziladi).
/// Kunbay — davomat kunlari (to'liq juftlik bo'lsa kunlik stavka); jadvalli — ScheduleCalculator kunlari, Σ kunlik = BasePay.
/// </summary>
public static class PaySheet
{
    public static SettingsPolicyDto PolicyDto(Domain.AppSettings s) => (s.OvertimePolicy switch
    {
        Domain.OvertimePolicy.Multiplier => new SettingsPolicyDto(s.LateGraceMinutes, OvertimeMode.Coefficient, OvertimeCoefficient: s.OvertimeValue),
        Domain.OvertimePolicy.FixedPerHour => new SettingsPolicyDto(s.LateGraceMinutes, OvertimeMode.HourlyRate,
            OvertimeHourlyRate: Domain.PayrollMath.RoundToSum(s.OvertimeValue)),
        _ => new SettingsPolicyDto(s.LateGraceMinutes, OvertimeMode.None),
    }) with { GreenPercent = s.GreenPercent, YellowPercent = s.YellowPercent, AbsentAfterMinutes = s.AbsentAfterMinutes }; // H12 chegaralari

    public static PaySheetRowDto Row(PayrollWorkspace ws, Domain.PayrollPeriod period, Domain.PayrollLine line)
    {
        var employee = ws.EmployeeOf(line);
        var attendance = ws.Analysis.GetValueOrDefault(employee.Id);
        var zone = ws.Zone;
        var first = period.Key.FirstDay;
        var last = first.AddMonths(1).AddDays(-1);
        var days = new List<PaySheetDayDto>();
        var plannedDays = 0;
        string? scheduleName = null;

        DateTimeOffset Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone);

        (bool Manual, string? Note) Corrections(DateOnly date)
        {
            var events = ws.Events.Where(e => e.EmployeeId == employee.Id && Domain.AttendanceRules.LocalDate(e.OccurredAt, zone) == date).ToHashSet();
            if (attendance?.Day(date) is { } day)
                foreach (var p in day.Pairs)
                {
                    events.Add(p.In);
                    if (p.Out is not null)
                        events.Add(p.Out);
                }
            var notes = events.Where(e => e.IsManual || e.IsVoided).OrderBy(e => e.OccurredAt)
                .Select(e => e.IsVoided ? $"× {Local(e.OccurredAt):HH:mm} — {e.VoidReason}" : $"{Local(e.OccurredAt):HH:mm} — {e.Note ?? "qo'lda"}")
                .Distinct()
                .ToList();
            return (notes.Count > 0, notes.Count > 0 ? string.Join("; ", notes) : null);
        }

        if (!line.IsSchedule)
        {
            for (var d = first; d <= last; d = d.AddDays(1))
            {
                if (attendance?.Day(d) is not { } day || day.Pairs.Count == 0)
                    continue;
                var (manual, note) = Corrections(d);
                days.Add(new PaySheetDayDto(d, null, day.Pairs[0].In.OccurredAt, day.Pairs.LastOrDefault(p => p.Out is not null)?.Out?.OccurredAt,
                    day.Entries, day.OutsideMinutes, day.Minutes, null, null, null, note, day.HasComplete ? line.DailyRate : 0, false, manual));
            }
        }
        else
        {
            var result = ws.CalculateSchedule(period, line);
            plannedDays = result.Days.Count(d => d.Shift is not null);
            // PDF «Shartlar»: oyning oxirgi kunidagi jadval (eski qobiq kabi)
            scheduleName = ws.ContextFor(employee.Id).AssignmentOn(last)?.ScheduleId is { } sid && ws.Schedules.TryGetValue(sid, out var schedule) ? schedule.Name : null;
            var pays = Domain.ScheduleCalculator.DistributeBasePay(line.MonthlySalary, line.PlannedMinutes,
                result.Days.Select(d => d.WorkedMinutes).ToList(), line.BasePay);
            var index = 0;
            foreach (var d in result.Days)
            {
                var (manual, note) = Corrections(d.Date);
                if (d.Excused is { } x)
                    note = string.IsNullOrEmpty(note) ? x.Note : $"{x.Note}; {note}";
                var plan = d.Shift is { } w ? $"{Local(w.Start):HH:mm}–{Local(w.End):HH:mm}" : null;
                var att = attendance?.Day(d.Date);
                days.Add(new PaySheetDayDto(d.Date, plan, d.FirstIn, d.LastOut, att?.Entries ?? 0, att?.OutsideMinutes ?? 0, d.WorkedMinutes,
                    d.LateMinutes, d.EarlyLeaveMinutes, d.OvertimeMinutes, note, pays[index++], d.Excused is not null, manual,
                    d.Excused is { } k ? k.Kind == Domain.ExcusedKind.Paid : null));
            }
        }

        return new PaySheetRowDto(
            employee.Id,
            employee.FullName,
            employee.TabelNo > 0 ? employee.TabelNo.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            ws.FindBranch(line.BranchId)?.Name,
            PayrollEndpoints.ModeOf(line.PayMode),
            line.MonthlySalary,
            line.DailyRate,
            line.IsSchedule ? Domain.PayrollMath.RoundToSum(line.HourlyRate) : null,
            line.DaysWorked,
            line.WorkedMinutes,
            line.Total,
            line.AdvanceTotal,
            line.Advances.Where(a => a.Kind == Domain.AdvanceKind.CarryOverDebt).Sum(a => a.Amount),
            line.Remainder,
            line.Advances.OrderBy(a => a.Date).ThenBy(a => a.CreatedAt).Select(a => PayrollEndpoints.ToDto(a, employee.Id)).ToList(),
            days,
            scheduleName,
            plannedDays,
            line.IsSchedule ? line.PlannedMinutes : 0,
            line.IsSchedule ? line.BasePay : 0,
            line.IsSchedule ? line.OvertimePay : 0,
            line.IsSchedule ? line.HourlyRate : null);
    }
}
