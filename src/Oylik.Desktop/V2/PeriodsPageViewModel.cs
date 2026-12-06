using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.ViewModels;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.V2;

/// <summary>Oylar ro'yxati qatori (TZ 5.5): Oy · Holat · Xodimlar · Jami · Avans · Qoldiq · Yopilgan sana — xulosa serverdan.</summary>
public sealed class PeriodRowV2(PeriodDto dto, TimeZoneInfo zone)
{
    public PeriodDto Dto { get; } = dto;
    public MonthKey Key => new(Dto.Year, Dto.Month);
    public string Month => Strings.Month(Key);
    public bool IsOpen => Dto.Status == PeriodStatus.Open;
    public bool IsClosed => !IsOpen;
    public string Status => IsOpen ? Strings.Open : Strings.Closed;
    public string Count => Dto.Summary is { } s ? s.Employees.ToString() : "—";
    public string Total => Dto.Summary is { } s ? NumberText.Money(s.TotalSalary) : "—";
    public string Advance => Dto.Summary is { } s ? NumberText.Money(s.TotalAdvance) : "—";
    public string Remainder => Dto.Summary is { } s ? NumberText.Money(s.TotalRemainder) : "—";
    public bool RemainderNegative => Dto.Summary is { TotalRemainder: < 0 };
    public string ClosedAt => Dto.ClosedAt is { } at ? TimeZoneInfo.ConvertTime(at, zone).ToString("dd.MM.yyyy HH:mm") : "—";
}

/// <summary>
/// B2.4 Oylar ekrani (TZ 5.5): ro'yxat, [Yangi oy] (R5 — ochiq oy bo'lmasa), [Ochish] (Oylik ekraniga), [Yopish] (R6, R6.5 tartib,
/// H11 ogohlantirishi), [Qayta ochish] (R8 — keyingi yopiq oylar zanjiri tasdiq bilan). Yopish va qayta ochish — faqat Admin (server Closers);
/// yangi oy — Admin/Buxgalter; Rahbar — faqat ko'rish.
/// </summary>
public sealed partial class PeriodsPageViewModel : ObservableObject
{
    private readonly IOylikApi _api;
    private readonly Func<IDialogs?> _dialogs;
    private readonly Action<Guid>? _openPeriod;
    private readonly Action<V2Page>? _navigate;
    private readonly TimeZoneInfo _zone;
    private int _version;

    public PeriodsPageViewModel(IOylikApi api, UserRole role, Func<IDialogs?> dialogs, Action<Guid>? openPeriod = null,
        Action<V2Page>? navigate = null, TimeZoneInfo? zone = null)
    {
        _api = api;
        Role = role;
        _dialogs = dialogs;
        _openPeriod = openPeriod;
        _navigate = navigate;
        _zone = zone ?? TimeZoneInfo.Local;
    }

    public UserRole Role { get; }

    /// <summary>Yangi oy — Admin/Buxgalter (server Writers).</summary>
    public bool CanEdit => Role is UserRole.Admin or UserRole.Buxgalter;

    /// <summary>Yopish / qayta ochish — faqat Admin (server Closers).</summary>
    public bool CanCloseReopen => Role == UserRole.Admin;

    public ObservableCollection<PeriodRowV2> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloseTip), nameof(CanCloseSelected), nameof(CanReopenSelected))]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(CloseCommand), nameof(ReopenCommand))]
    private PeriodRowV2? _selected;

    [ObservableProperty] private string _newPeriodText = Strings.NewPeriod;

    /// <summary>R5: ochiq oy bo'lsa «Yangi oy» o'chiq — sababi ToolTip'da (aks holda null).</summary>
    [ObservableProperty] private string? _newPeriodTip;

    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isEmpty;

    private PeriodRowV2? OldestOpen => Items.Where(i => i.IsOpen).OrderBy(i => i.Key).FirstOrDefault();

    /// <summary>R5: yangi oy — oxirgi oydan keyingisi (oy yo'q bo'lsa — joriy oy).</summary>
    public MonthKey NextKey => Items.OrderByDescending(i => i.Key).FirstOrDefault() is { } last
        ? last.Key.Next()
        : new MonthKey(DateTime.Today.Year, DateTime.Today.Month);

    public bool CanNewPeriod => CanEdit && OldestOpen is null;

    /// <summary>R6.5: oldingi oy ochiq bo'lsa — yopilmaydi (ToolTip'da sababi).</summary>
    public string? CloseTip => Selected is { IsOpen: true } s && OldestOpen is { } oldest && oldest.Key < s.Key
        ? Strings.Domain(new DomainException(DomainError.PreviousPeriodOpen, "", oldest.Key))
        : null;

    public bool CanCloseSelected => CanCloseReopen && Selected is { IsOpen: true } && CloseTip is null;
    public bool CanReopenSelected => CanCloseReopen && Selected is { IsClosed: true };

    public async Task LoadAsync()
    {
        var version = ++_version;
        try
        {
            var periods = await _api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods);
            if (version != _version)
                return;
            Apply(periods);
            Error = null;
        }
        catch (ServerUnavailableException)
        {
            // qobiq qatlami
        }
        catch (ApiException ex)
        {
            if (version == _version)
                Error = V2Errors.Text(ex);
        }
    }

    private void Apply(List<PeriodDto> periods)
    {
        var selected = Selected?.Dto.Id;
        Items.Clear();
        foreach (var p in periods.OrderByDescending(p => (p.Year, p.Month)))
            Items.Add(new PeriodRowV2(p, _zone));
        IsEmpty = Items.Count == 0;
        Selected = Items.FirstOrDefault(i => i.Dto.Id == selected) ?? Items.FirstOrDefault();
        RefreshState();
    }

    /// <summary>Til almashdi — oy nomlari (qatorlar qayta yaratiladi, tanlov saqlanadi) va tugma matnlari.</summary>
    public void RefreshTexts()
    {
        if (Items.Count > 0)
        {
            var selected = Selected?.Dto.Id;
            var rows = Items.Select(i => new PeriodRowV2(i.Dto, _zone)).ToList();
            Items.Clear();
            foreach (var r in rows)
                Items.Add(r);
            Selected = Items.FirstOrDefault(i => i.Dto.Id == selected) ?? Items[0];
        }
        RefreshState();
    }

    private void RefreshState()
    {
        NewPeriodText = $"{Strings.NewPeriod} — {Strings.Month(NextKey)}";
        NewPeriodTip = OldestOpen is { } open && CanEdit ? Strings.OpenPeriodFirst(open.Key) : null;
        OnPropertyChanged(nameof(CanNewPeriod));
        OnPropertyChanged(nameof(CloseTip));
        OnPropertyChanged(nameof(CanCloseSelected));
        OnPropertyChanged(nameof(CanReopenSelected));
        NewPeriodCommand.NotifyCanExecuteChanged();
        CloseCommand.NotifyCanExecuteChanged();
        ReopenCommand.NotifyCanExecuteChanged();
    }

    public Task OnNudge(SyncNudge nudge) =>
        nudge.Topic is SyncTopic.Payroll or SyncTopic.Employees or SyncTopic.All ? LoadAsync() : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanNewPeriod))]
    public async Task NewPeriodAsync()
    {
        if (!CanNewPeriod || _dialogs() is not { } dialogs)
            return;
        var key = NextKey;
        if (!await dialogs.ConfirmAsync(Strings.ConfirmNewPeriod(Strings.Month(key)), Strings.NewPeriod, Strings.Cancel))
            return;
        if (await RunAsync(() => _api.PostAsync<PeriodDto>(ApiV2.Routes.Periods, new CreatePeriodRequest(key.Year, key.Month))))
            await LoadAsync();
    }

    private bool HasSelected() => Selected is not null;

    [RelayCommand(CanExecute = nameof(HasSelected))]
    private void Open()
    {
        if (Selected is { } s)
            _openPeriod?.Invoke(s.Dto.Id);
    }

    private bool CanClose() => CanCloseSelected;

    /// <summary>R6: tasdiq (qarzdorlar soni oy sahifasidan); H11: tasdiqlanmagan voqealar — [Ro'yxatga o'tish] [Baribir yopish] [Bekor qilish].</summary>
    [RelayCommand(CanExecute = nameof(CanClose))]
    public async Task CloseAsync()
    {
        if (!CanCloseSelected || Selected is not { } row || _dialogs() is not { } dialogs)
            return;
        var month = row.Month;
        PayrollPageDto? page = null;
        if (!await RunAsync(async () => page = await _api.GetAsync<PayrollPageDto>(ApiV2.Routes.Period(row.Dto.Id))))
            return;
        var debtors = page!.Lines.Count(l => l.Remainder < 0);
        if (!await dialogs.ConfirmAsync(Strings.ConfirmCloseV2(month, debtors), Strings.ClosePeriod, Strings.Cancel))
            return;
        await RunAsync(async () =>
        {
            var res = await _api.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(row.Dto.Id), new ClosePeriodRequest());
            if (PayrollPageViewModel.UnconfirmedCount(res.Warnings) is not { } count)
                return;
            var choice = await dialogs.ChooseAsync(Strings.UnconfirmedTitle, Strings.UnconfirmedMessage(count, month),
                Strings.GoToList, Strings.CloseAnyway, Strings.Cancel);
            if (choice == 0)
                _navigate?.Invoke(V2Page.Attendance);
            if (choice == 1)
                await _api.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(row.Dto.Id), new ClosePeriodRequest(Force: true));
        }, row.Key);
        await LoadAsync();
    }

    private bool CanReopen() => CanReopenSelected;

    /// <summary>R8: shu oy va undan keyingi barcha yopiq oylar qayta ochiladi — tasdiqda ro'yxati.</summary>
    [RelayCommand(CanExecute = nameof(CanReopen))]
    public async Task ReopenAsync()
    {
        if (!CanReopenSelected || Selected is not { } row || _dialogs() is not { } dialogs)
            return;
        var later = Items.Where(i => i.IsClosed && i.Key > row.Key).Select(i => i.Key).OrderBy(k => k).ToList();
        if (!await dialogs.ConfirmAsync(Strings.ConfirmReopen(row.Month, Strings.ReopenLaterMonths(later)), Strings.ReopenPeriod, Strings.Cancel))
            return;
        if (await RunAsync(() => _api.PostAsync<List<PeriodDto>>(ApiV2.Routes.ReopenPeriod(row.Dto.Id), null), row.Key))
            await LoadAsync();
    }

    private async Task<bool> RunAsync(Func<Task> action, MonthKey? month = null)
    {
        try
        {
            await action();
            Error = null;
            return true;
        }
        catch (ServerUnavailableException)
        {
            return false; // qobiq qatlami
        }
        catch (ApiException ex)
        {
            Error = ex.Code == ProblemCodes.PeriodOpenExists && OldestOpen is { } open
                ? Strings.OpenPeriodFirst(open.Key)
                : V2Errors.Text(ex, month);
            return false;
        }
    }

    [RelayCommand]
    private void DismissError() => Error = null;
}
