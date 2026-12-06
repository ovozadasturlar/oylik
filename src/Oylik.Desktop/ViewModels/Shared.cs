using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Views;

namespace Oylik.Desktop.ViewModels;

// B2.8b: eski qobiq olib tashlangach v2 ishlatadigan umumiy kichik turlar (avval eski ViewModel fayllarida edi).

public abstract partial class DialogViewModel : ObservableObject
{
    public event Action? CloseRequested;
    protected void Close() => CloseRequested?.Invoke();
}

public enum EmployeeFilter { Active, Inactive, All }

/// <summary>Jadval tanlovi (Jadvalsiz + shablonlar).</summary>
public sealed record ScheduleChoice(WorkSchedule? Schedule)
{
    public string Label => Schedule is null ? Strings.ScheduleNone : Strings.ScheduleName(Schedule);
    public string Summary => Schedule is null ? "" : Strings.ScheduleSummary(Schedule);
    public override string ToString() => Label;
}

/// <summary>Vaqt/davomiylik kiritish: `8:00`, `08:00`, `8.30`, `9` (soat), `24:00`.</summary>
public static class TimeInput
{
    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact((text ?? "").Trim(), ["H:mm", "HH:mm", "H.mm", "HH.mm", "%H"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    public static bool TryParseDuration(string? text, out int minutes)
    {
        minutes = 0;
        var t = (text ?? "").Trim().Replace('.', ':');
        var parts = t.Split(':');
        if (parts.Length is < 1 or > 2 || !int.TryParse(parts[0], out var h) || h < 0)
            return false;
        var m = 0;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out m) || m is < 0 or > 59))
            return false;
        minutes = h * 60 + m;
        return minutes is >= WorkSchedule.MinDuration and <= WorkSchedule.MaxDuration;
    }
}

/// <summary>Hafta kuni tugmasi (Du…Ya).</summary>
public sealed partial class WeekDayToggle(DayOfWeek day, bool isChecked) : ObservableObject
{
    public DayOfWeek Day { get; } = day;
    public string Label => Strings.WeekDayShort(Day);
    [ObservableProperty] private bool _isChecked = isChecked;
}

public sealed class AttendanceDayHeader(DateOnly date, bool isToday)
{
    public string Number => date.Day.ToString(CultureInfo.InvariantCulture);
    public string WeekDay => Strings.WeekDayShort(date.DayOfWeek);
    public IBrush Background => isToday ? AttendanceBrushes.TodayBg : AttendanceBrushes.HeaderBg;
    public IBrush Foreground => isToday ? AttendanceBrushes.TodayText : date.DayOfWeek == DayOfWeek.Sunday ? AttendanceBrushes.Sunday : AttendanceBrushes.Muted;
}

/// <summary>Davomat kataklari ranglari — mavzuga qarab (AppStyles.axaml, <see cref="Palette"/>).</summary>
public static class AttendanceBrushes
{
    public static readonly IBrush Full = Palette.Get("AttFullBrush");
    public static readonly IBrush Partial = Palette.Get("AttPartialBrush");
    public static readonly IBrush Short = Palette.Get("AttShortBrush");
    public static readonly IBrush NameLate = Palette.Get("NameLateBrush");
    public static readonly IBrush NameAbsent = Palette.Get("NameAbsentBrush");
    public static readonly IBrush Open = Palette.Get("AttOpenBrush");
    public static readonly IBrush OpenText = Palette.Get("DebtText");
    public static readonly IBrush Inside = Palette.Get("OkBg");
    public static readonly IBrush InsideText = Palette.Get("SuccessBrush");
    public static readonly IBrush Empty = Palette.Get("SurfaceBrush");
    public static readonly IBrush SundayBg = Palette.Get("AttSundayBrush");
    public static readonly IBrush HeaderBg = Palette.Get("SurfaceAltBrush");
    public static readonly IBrush TodayBg = Palette.Get("TodayBrush");
    public static readonly IBrush TodayText = Palette.Get("TodayText");
    public static readonly IBrush Sunday = Palette.Get("FaintBrush");
    public static readonly IBrush Muted = Palette.Get("MutedBrush");
    public static readonly IBrush Ink = Palette.Get("InkBrush");
    public static readonly IBrush Selected = Palette.Get("SelectedCellBrush");
    public static readonly IBrush CellBorder = Palette.Get("CellBorderBrush");
    public static readonly IBrush NavActive = Palette.Get("NavActiveBrush");
    public static readonly IBrush NavActiveText = Palette.Get("NavActiveText");
}
