using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.ViewModels;
using Oylik.Desktop.Views;

namespace Oylik.Desktop.V2;

/// <summary>
/// Oylik jadvalining qatori (server <see cref="PayrollLineDto"/>). <see cref="Confirmed"/> — server tasdiqlagan holat;
/// <see cref="Line"/> — ko'rinish: tasdiqlangan + hali javobi kelmagan optimistik o'zgarishlar (navbat tartibida).
/// Tahrirdagi katak <see cref="GridRowViewModel.IsEditing"/> bilan himoyalanadi (turtki terilayotgan matnni yo'qotmaydi).
/// </summary>
public sealed partial class PayrollLineRow : OptimisticRow<PayrollLineDto>
{
    private static readonly IBrush Ink = Palette.Get("InkBrush");
    private static readonly IBrush Negative = Palette.Get("NegativeBrush");
    private static readonly IBrush NameAbsent = Palette.Get("NameAbsentBrush");
    private static readonly IBrush Manual = Palette.Get("ManualBrush");

    private readonly PayrollPageViewModel _parent;

    public PayrollLineRow(PayrollPageViewModel parent, PayrollLineDto line) : base(line) => _parent = parent;

    public Guid EmployeeId => Confirmed.EmployeeId;

    [ObservableProperty] private int _no;

    // ---------- Ko'rinish ----------

    public string Name => Line.FullName;
    public string SearchKey => Line.FullName;
    public string NameText => Line.FullName;

    /// <summary>R1: qo'lda kiritilgan Kunlik — ko'k kursiv (AppStyles: <c>daily</c>); jadvalli qatorda Summa — soatlik stavka.</summary>
    public bool IsManualDaily => Line.DailyRateIsManual && !IsSchedule;
    public IBrush DailyBrush => IsManualDaily ? Manual : Ink;
    public FontStyle DailyFontStyle => IsManualDaily ? FontStyle.Italic : FontStyle.Normal;
    public bool IsSchedule => Line.CalcMode == CalcMode.Schedule;

    /// <summary>H12: jadvalli xodim bugun kelmagan — ism katagi bo'yaladi. Belgi yo'q — Transparent (hit-test uchun).</summary>
    public IBrush NameBackground => Line.AbsentToday ? NameAbsent : Brushes.Transparent;
    public string NameTip => Line.AbsentToday ? $"{Name}\n{Strings.StatusAbsent}" : Name;

    public string SalaryText
    {
        get => NumberText.Money(Line.MonthlySalary);
        set
        {
            if (!ShortInput.TryParse(value, AmountField.MonthlySalary, _parent.ShortInputEnabled, out var salary))
            {
                _parent.Reject(this, Strings.InvalidNumber);
                return;
            }
            if (salary == Line.MonthlySalary)
                return;
            _parent.Save(this, l => l with { MonthlySalary = salary }, () => new UpdateLineRequest(MonthlySalary: salary));
        }
    }

    /// <summary>H9: jadvalli qatorda Summa = soatlik stavka, Kun = ishlangan soat — tahrirlanmaydi.</summary>
    public string DailyText
    {
        get => IsSchedule ? Strings.Rate(Line.HourlyRate ?? 0) : NumberText.Money(Line.DailyRate);
        set
        {
            if (IsSchedule)
                return;
            if (!ShortInput.TryParse(value, AmountField.DailyRate, _parent.ShortInputEnabled, out var daily))
            {
                _parent.Reject(this, Strings.InvalidNumber);
                return;
            }
            if (daily == Line.DailyRate && Line.DailyRateIsManual)
                return;
            _parent.Save(this, l => l with { DailyRate = daily, DailyRateIsManual = true }, () => new UpdateLineRequest(DailyRate: daily));
        }
    }

    public string DaysText
    {
        get => IsSchedule ? Strings.HoursMinutes(Line.WorkedMinutes ?? 0) : NumberText.Days(Line.DaysWorked);
        set
        {
            if (IsSchedule)
                return;
            if (string.IsNullOrWhiteSpace(value))
                value = "0";
            if (!NumberText.TryParseDays(value, out var days))
            {
                _parent.Reject(this, Strings.InvalidDays);
                return;
            }
            if (days == Line.DaysWorked)
                return;
            _parent.Save(this, l => l with { DaysWorked = days }, () => new UpdateLineRequest(DaysWorked: days));
        }
    }

    public string? ScheduleTip => IsSchedule ? Strings.HourlyRateTip(Line.HourlyRate ?? 0) : null;
    public string TotalText => NumberText.Money(Line.Total);
    public string AdvanceText => NumberText.Money(Line.AdvanceTotal);
    public string RemainderText => NumberText.Money(Line.Remainder);
    public bool HasDebt => Line.DebtCarried > 0;
    public bool IsZeroAdvance => Line.AdvanceTotal == 0;
    public bool IsNegative => Line.Remainder < 0;
    public IBrush RemainderBrush => IsNegative ? Negative : Ink;
    public FontWeight RemainderWeight => IsNegative ? FontWeight.SemiBold : FontWeight.Normal;

    // ---------- A9 ----------

    private int AttendedDays => (int)(Line.AttendanceDays ?? 0);
    private decimal AttendedHours => Line.AttendanceHours ?? 0;
    public bool HasAttendanceHint => !IsSchedule && Line.AttendanceDays > 0;
    public bool AttendanceMatches => HasAttendanceHint && Line.AttendanceDays == Line.DaysWorked;
    public bool CanCopyAttendance => HasAttendanceHint && _parent.CanEditOpen && !AttendanceMatches;
    public string AttendanceText => HasAttendanceHint ? Strings.AttendanceShort(AttendedDays, AttendedHours) : "";
    public string? AttendanceTip => !HasAttendanceHint ? null
        : !_parent.IsOpen ? Strings.CopyTipClosed(AttendedDays, AttendedHours)
        : AttendanceMatches ? Strings.CopyTipSame(AttendedDays, AttendedHours)
        : Strings.CopyTip(AttendedDays, AttendedHours);
}
