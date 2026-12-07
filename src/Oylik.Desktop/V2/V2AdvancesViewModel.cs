using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.ViewModels;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;

namespace Oylik.Desktop.V2;

public sealed class V2AdvanceItem(AdvanceDto advance)
{
    public AdvanceDto Advance { get; } = advance;
    public string DateText => Advance.Date.ToString("dd.MM.yyyy");
    public string AmountText => NumberText.Money(Advance.Amount);
    public bool IsDebt => Advance.IsDebtCarry;
    public bool IsCash => !IsDebt;
    public string KindText => IsDebt ? Strings.KindDebt : Strings.KindCash;
    public string Note => Advance.Note ?? "—";
    public string? Tooltip => IsDebt ? Strings.DebtTooltip(Strings.PreviousMonthFallback) : null;
}

/// <summary>5.3 Avanslar oynasi (server): ro'yxat, qo'shish, o'chirish (R8 qarzi — o'chirilmaydi). O'zgarishdan keyin Oylik sahifasi qayta o'qiladi.</summary>
public sealed partial class V2AdvancesViewModel : DialogViewModel
{
    private readonly IOylikApi _api;
    private readonly PeriodDto _period;
    private readonly PayrollLineRow _row;
    private readonly bool _shortInput;
    private readonly Func<Task> _changed;
    private readonly IDialogs? _dialogs;

    /// <summary>Server avans izohi chegarasi (PayrollEndpoints.AddAdvance).</summary>
    public const int MaxNoteLength = 200;

    /// <summary>B4 (3a): qo'shish so'rovining Id'si — oyna ochilganda; qayta urinishda o'sha, saqlangach (yoki ID_CONFLICT) yangisi.</summary>
    private Guid _requestId = Guid.NewGuid();

    public V2AdvancesViewModel(IOylikApi api, PeriodDto period, PayrollLineRow row, bool canEdit, bool shortInput, DateOnly today, Func<Task> changed,
        IDialogs? dialogs = null)
    {
        _api = api;
        _period = period;
        _row = row;
        _shortInput = shortInput;
        _changed = changed;
        _dialogs = dialogs;
        IsOpen = canEdit && period.Status == PeriodStatus.Open;
        var key = new MonthKey(period.Year, period.Month);
        Title = Strings.AdvancesTitle(row.Name, Strings.Month(key));
        NewDate = (today.Year == key.Year && today.Month == key.Month ? today : key.FirstDay).ToDateTime(TimeOnly.MinValue);
        MonthStart = key.FirstDay.ToDateTime(TimeOnly.MinValue);
        MonthEnd = key.FirstDay.AddMonths(1).AddDays(-1).ToDateTime(TimeOnly.MinValue);
        RefreshSummary();
    }

    public string Title { get; }
    public bool IsOpen { get; }

    /// <summary>Sana tanlash chegarasi — avans sanasi oy ichida (server ham tekshiradi, B4 2e).</summary>
    public DateTime MonthStart { get; }
    public DateTime MonthEnd { get; }
    public ObservableCollection<V2AdvanceItem> Items { get; } = [];

    [ObservableProperty] private DateTime? _newDate;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AmountPreview))] private string _newAmountText = "";
    [ObservableProperty] private string _newNote = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _totalText = "";

    public string AmountPreview =>
        ShortInput.TryParse(NewAmountText, AmountField.Advance, _shortInput, out var v) && v > 0 ? "→ " + NumberText.Money(v) : "";

    public async Task LoadAsync()
    {
        try
        {
            var list = await _api.GetAsync<List<AdvanceDto>>($"{ApiV2.Routes.PeriodAdvances(_period.Id)}?employeeId={_row.EmployeeId}");
            Items.Clear();
            foreach (var a in list)
                Items.Add(new V2AdvanceItem(a));
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
        RefreshSummary();
    }

    private void RefreshSummary()
    {
        var line = _row.Line;
        TotalText = Strings.AdvancesTotal(NumberText.Money(line.AdvanceTotal));
        Summary = Strings.AdvancesSummary(NumberText.Money(line.Total), NumberText.Money(line.AdvanceTotal), NumberText.Money(line.Remainder));
    }

    [RelayCommand]
    public async Task AddAsync()
    {
        Error = null;
        if (!IsOpen)
            return;
        if (!ShortInput.TryParse(NewAmountText, AmountField.Advance, _shortInput, out var amount) || amount <= 0)
        {
            Error = Strings.InvalidNumber;
            return;
        }
        var month = new MonthKey(_period.Year, _period.Month);
        var date = NewDate is { } picked ? DateOnly.FromDateTime(picked) : month.FirstDay;
        if (new MonthKey(date.Year, date.Month) != month)
        {
            Error = Strings.AdvanceDateOutsideMonth(Strings.Month(month));
            return;
        }
        var note = string.IsNullOrWhiteSpace(NewNote) ? null : NewNote.Trim();
        try
        {
            await _api.PostAsync<AdvanceDto>(ApiV2.Routes.PeriodAdvances(_period.Id),
                new CreateAdvanceRequest(_row.EmployeeId, date, amount, note, _requestId));
        }
        catch (ServerUnavailableException)
        {
            Error = Strings.SaveResultUnknown; // xom tarmoq xatosi emas; qayta bosish — o'sha Id
            return;
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.IdConflict)
        {
            _requestId = Guid.NewGuid(); // avvalgi urinish boshqa qiymat bilan saqlangan — ro'yxatda ko'rinadi
            await _changed();
            await LoadAsync();
            Error = V2Errors.Text(ex);
            return;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex, new MonthKey(_period.Year, _period.Month));
            return;
        }
        _requestId = Guid.NewGuid();
        NewAmountText = "";
        NewNote = "";
        await _changed();
        await LoadAsync();
    }

    [RelayCommand]
    public async Task RemoveAsync(V2AdvanceItem? item)
    {
        if (item is null || item.IsDebt || !IsOpen)
            return;
        Error = null;
        if (_dialogs is not null && !await _dialogs.ConfirmAsync(Strings.ConfirmDeleteAdvance(item.DateText, item.AmountText)))
            return;
        try
        {
            await _api.DeleteAsync(ApiV2.Routes.Advance(item.Advance.Id));
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex, new MonthKey(_period.Year, _period.Month));
            return;
        }
        await _changed();
        await LoadAsync();
    }

    [RelayCommand]
    private void Done() => Close();
}
