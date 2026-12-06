using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.ViewModels;
using ScheduleKind = Oylik.Contracts.V2.ScheduleKind;

namespace Oylik.Desktop.V2;

/// <summary>
/// B2.5 / H1: ish jadvali shablonini qo'shish, tahrirlash yoki nusxalash (server). Hafta kunlari serverda 1..7 (Du=1, Ya=7).
/// Namuna jadval nomi tarjimada ko'rsatiladi — o'zgartirilmasa serverdagi asl nomi saqlanadi.
/// </summary>
public sealed partial class V2ScheduleEditViewModel : DialogViewModel
{
    private static readonly DayOfWeek[] Order =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    private readonly IOylikApi _api;
    private readonly ScheduleDto? _original;
    private readonly string? _originalShownName;

    public V2ScheduleEditViewModel(IOylikApi api, ScheduleDto? original, ScheduleDto? template = null)
    {
        _api = api;
        _original = original;
        var source = original ?? template;
        var s = source is not null
            ? V2Schedules.ToDomain(source)
            : new WorkSchedule { Kind = Core.Domain.ScheduleKind.Weekly, WeekDays = WorkSchedule.MondayToSaturday, BreakMinutes = 60 };
        _originalShownName = original is not null ? Strings.ScheduleName(s) : null;
        Name = original is not null ? _originalShownName! : template is not null ? Strings.ScheduleCopyName(Strings.ScheduleName(s)) : "";
        IsCycle = s.Kind == Core.Domain.ScheduleKind.Cycle;
        WorkDays = Math.Max(1, s.CycleWorkDays);
        OffDays = s.CycleOffDays;
        StartText = s.StartTime.ToString("HH:mm");
        DurationText = Strings.HoursMinutes(s.DurationMinutes);
        BreakMinutes = s.BreakMinutes;
        foreach (var d in Order)
            Days.Add(new WeekDayToggle(d, s.WorksOn(d)));
    }

    public string Title => _original is null ? Strings.NewScheduleTitle : Strings.EditScheduleTitle;
    public ObservableCollection<WeekDayToggle> Days { get; } = [];

    [ObservableProperty] private string _name = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsWeekly))] private bool _isCycle;
    [ObservableProperty] private decimal? _workDays = 1;
    [ObservableProperty] private decimal? _offDays = 1;
    [ObservableProperty] private string _startText = "08:00";
    [ObservableProperty] private string _durationText = "9:00";
    [ObservableProperty] private decimal? _breakMinutes;
    [ObservableProperty] private string? _error;

    public bool IsWeekly
    {
        get => !IsCycle;
        set => IsCycle = !value;
    }

    /// <summary>Saqlangan shablon (null — bekor qilindi).</summary>
    public ScheduleDto? Saved { get; private set; }

    [RelayCommand]
    private void Cancel() => Close();

    [RelayCommand]
    public async Task SaveAsync()
    {
        Error = null;
        if (!TimeInput.TryParseTime(StartText, out var start))
        {
            Error = Strings.InvalidTime;
            return;
        }
        if (!TimeInput.TryParseDuration(DurationText, out var duration))
        {
            Error = Strings.InvalidDuration;
            return;
        }
        var name = Name.Trim();
        if (_original is not null && name == _originalShownName)
            name = _original.Name; // namuna nomi — tarjima emas, asli saqlanadi
        var request = new SaveScheduleRequest(
            name,
            IsCycle ? ScheduleKind.Cycle : ScheduleKind.Weekly,
            start.ToString("HH:mm"),
            duration,
            (int)(BreakMinutes ?? 0),
            IsCycle ? null : Days.Where(d => d.IsChecked).Select(d => d.Day == DayOfWeek.Sunday ? 7 : (int)d.Day).ToList(),
            IsCycle ? (int)(WorkDays ?? 1) : 0,
            IsCycle ? (int)(OffDays ?? 0) : 0,
            _original?.RowVersion ?? "");
        try
        {
            Saved = _original is null
                ? await _api.PostAsync<ScheduleDto>(ApiV2.Routes.Schedules, request)
                : await _api.PatchAsync<ScheduleDto>(ApiV2.Routes.Schedule(_original.Id), request);
            Close();
        }
        catch (ServerUnavailableException)
        {
            // qobiq qatlami; oyna ochiq qoladi
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
    }
}
