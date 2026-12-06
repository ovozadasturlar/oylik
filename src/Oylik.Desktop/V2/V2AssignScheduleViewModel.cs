using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.ViewModels;

namespace Oylik.Desktop.V2;

/// <summary>Xodimlar → Jadval katagi (H9, H13.5): jadval «shu sanadan», navbatli jadvalda birinchi ish kuni; «Jadvalsiz» — chiqarish.</summary>
public sealed partial class V2AssignScheduleViewModel : DialogViewModel
{
    private readonly IOylikApi _api;
    private readonly EmployeeRow _row;

    public V2AssignScheduleViewModel(IOylikApi api, EmployeeRow row, IReadOnlyList<ScheduleDto> schedules, DateOnly defaultFrom, DateOnly today)
    {
        _api = api;
        _row = row;
        Choices = [new ScheduleChoice(null), .. schedules.Select(s => new ScheduleChoice(V2Schedules.ToDomain(s)))];
        SelectedChoice = Choices.FirstOrDefault(c => c.Schedule?.Id == row.Line.ScheduleId) ?? Choices[0];
        EffectiveFrom = defaultFrom.ToDateTime(TimeOnly.MinValue);
        CycleAnchor = today.ToDateTime(TimeOnly.MinValue);
        Current = row.Line.ScheduleFrom is { } from && SelectedChoice.Schedule is { } s
            ? $"{Strings.ScheduleName(s)} · {Strings.FromDate(from)}"
            : Strings.ScheduleNone;
    }

    public string Title => Strings.AssignTitle(_row.Name);
    public IReadOnlyList<ScheduleChoice> Choices { get; }
    public string Current { get; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsCycle))] private ScheduleChoice? _selectedChoice;
    [ObservableProperty] private DateTime? _effectiveFrom;
    [ObservableProperty] private DateTime? _cycleAnchor;
    [ObservableProperty] private string? _error;

    public bool IsCycle => SelectedChoice?.Schedule?.Kind == Core.Domain.ScheduleKind.Cycle;

    /// <summary>Muvaffaqiyatli biriktirilgandan keyingi xodim (null — o'zgarmadi).</summary>
    public EmployeeV2Dto? Result { get; private set; }

    [RelayCommand]
    public async Task AssignAsync()
    {
        Error = null;
        if (EffectiveFrom is not { } from)
        {
            Error = Strings.InvalidDate;
            return;
        }
        DateOnly? anchor = IsCycle && CycleAnchor is { } a ? DateOnly.FromDateTime(a) : null;
        try
        {
            Result = await _api.PutAsync<EmployeeV2Dto>(ApiV2.Routes.EmployeeSchedule(_row.Id),
                new AssignScheduleRequest(SelectedChoice?.Schedule?.Id, DateOnly.FromDateTime(from), anchor));
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
            return;
        }
        Close();
    }

    [RelayCommand]
    private void Done() => Close();
}

/// <summary>
/// Kun istisnolari (TZ 8, H2, H8): dam / boshqa smena / sababli (to'lanadigan yoki yo'q) va bekor qilish. Davomat ekranining kun
/// menyusi (B2.3) shu yerdan chaqiradi. Izoh majburiy (server).
/// </summary>
public static class V2EmployeeDays
{
    public static Task SetOffAsync(IOylikApi api, Guid employeeId, DateOnly date, string note) =>
        api.PutAsync<object>(ApiV2.Routes.EmployeeDay(employeeId, date), new DayOverrideRequest(DayOverrideKind.Off, Note: note));

    /// <param name="breakMinutes">null — jadval shablonidagi tanaffus (B4 2b), 0 — tanaffussiz.</param>
    public static Task SetShiftAsync(IOylikApi api, Guid employeeId, DateOnly date, TimeOnly start, int durationMinutes, int? breakMinutes, string note) =>
        api.PutAsync<object>(ApiV2.Routes.EmployeeDay(employeeId, date),
            new DayOverrideRequest(DayOverrideKind.Shift, Start: start.ToString("HH:mm"), DurationMinutes: durationMinutes, Note: note, BreakMinutes: breakMinutes));

    public static Task SetExcusedAsync(IOylikApi api, Guid employeeId, DateOnly date, bool paid, string note) =>
        api.PutAsync<object>(ApiV2.Routes.EmployeeDay(employeeId, date), new DayOverrideRequest(DayOverrideKind.Excused, Paid: paid, Note: note));

    public static Task ClearAsync(IOylikApi api, Guid employeeId, DateOnly date, string note) =>
        api.DeleteAsync($"{ApiV2.Routes.EmployeeDay(employeeId, date)}?note={Uri.EscapeDataString(note)}");
}
