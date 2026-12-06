using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.ViewModels;
using Oylik.Desktop.Views;
using CalcMode = Oylik.Contracts.V2.CalcMode;
using EmployeeFilter = Oylik.Desktop.ViewModels.EmployeeFilter;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.V2;

/// <summary>Xodimlar jadvalining qatori (server <see cref="EmployeeV2Dto"/>); har katak tasdiqlanganda optimistik yoziladi.</summary>
public sealed partial class EmployeeRow : OptimisticRow<EmployeeV2Dto>
{
    private static readonly IBrush Ink = Palette.Get("InkBrush");
    private static readonly IBrush Faced = Palette.Get("SuccessBrush");
    private static readonly IBrush NoFace = Palette.Get("FaintBrush");
    private static readonly IBrush Manual = Palette.Get("ManualBrush");

    private readonly EmployeesPageViewModel _parent;

    public EmployeeRow(EmployeesPageViewModel parent, EmployeeV2Dto employee) : base(employee) => _parent = parent;

    public Guid Id => Confirmed.Id;

    [ObservableProperty] private int _no;

    public string TabelNo => Line.TabelNo ?? "";
    public string Name => Line.FullName;

    public string NameText
    {
        get => Line.FullName;
        set
        {
            var name = value?.Trim() ?? "";
            if (name.Length == 0)
            {
                _parent.Reject(this, Strings.NameRequired);
                return;
            }
            if (name != Line.FullName)
                _parent.Save(this, e => e with { FullName = name }, () => new UpdateEmployeeRequest(FullName: name));
        }
    }

    public string NoteText
    {
        get => Line.Note ?? "";
        set
        {
            var note = value?.Trim() ?? "";
            if (note != (Line.Note ?? ""))
                _parent.Save(this, e => e with { Note = note.Length == 0 ? null : note }, () => new UpdateEmployeeRequest(Note: note));
        }
    }

    /// <summary>R11 qisqa kiritish; karta (keyingi oylar uchun) — ochiq oy qatori Oylik ekranida (R9 qator → karta).</summary>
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
            if (salary != Line.MonthlySalary)
                _parent.Save(this, e => e with { MonthlySalary = salary }, () => new UpdateEmployeeRequest(MonthlySalary: salary));
        }
    }

    public string DailyText
    {
        get => NumberText.Money(Line.DailyRate);
        set
        {
            if (!ShortInput.TryParse(value, AmountField.DailyRate, _parent.ShortInputEnabled, out var daily) || daily <= 0)
            {
                _parent.Reject(this, Strings.InvalidNumber);
                return;
            }
            if (daily != Line.DailyRate || !Line.DailyRateIsManual)
                _parent.Save(this, e => e with { DailyRate = daily, DailyRateIsManual = true }, () => new UpdateEmployeeRequest(DailyRate: daily));
        }
    }

    /// <summary>R1: qo'lda kiritilgan Kunlik — ko'k kursiv (AppStyles: <c>daily</c>), «↺» bilan avtoga qaytadi.</summary>
    public bool IsManualDaily => Line.DailyRateIsManual;
    public IBrush DailyBrush => IsManualDaily ? Manual : Ink;
    public FontStyle DailyFontStyle => IsManualDaily ? FontStyle.Italic : FontStyle.Normal;
    public bool CanResetDaily => IsManualDaily && _parent.CanEdit;

    /// <summary>«↺»: Kunlik avtomatik (Oklad ÷ kunlar) — server karta va ochiq oy qatorlarini qayta hisoblaydi (PATCH DailyRate=0).</summary>
    [RelayCommand]
    private void ResetDaily()
    {
        if (IsManualDaily)
            _parent.Save(this, e => e with { DailyRateIsManual = false }, () => new UpdateEmployeeRequest(DailyRate: 0));
    }

    public bool IsActive
    {
        get => Line.IsActive;
        set
        {
            if (value != Line.IsActive)
                _parent.Save(this, e => e with { IsActive = value }, () => new UpdateEmployeeRequest(IsActive: value), activeChanged: true);
        }
    }

    public IReadOnlyList<BranchOption> BranchChoices => _parent.BranchChoices;

    /// <summary>Tarmoq katagi: <see cref="Guid.Empty"/> — belgilanmagan.</summary>
    public BranchOption? Branch
    {
        get => BranchChoices.FirstOrDefault(o => o.Id == (Line.BranchId ?? Guid.Empty));
        set
        {
            if (value?.Id is not { } id || id == (Line.BranchId ?? Guid.Empty))
                return;
            _parent.Save(this, e => e with { BranchId = id == Guid.Empty ? null : id }, () => new UpdateEmployeeRequest(BranchId: id));
        }
    }

    public IReadOnlyList<string> PayModeChoices => _parent.PayModeChoices;

    /// <summary>Kunbay (0) / Jadval bo'yicha (1) — karta va ochiq oy qatorlari (server, H9).</summary>
    public int PayModeIndex
    {
        get => (int)Line.CalcMode;
        set
        {
            if (value < 0 || (CalcMode)value == Line.CalcMode)
                return;
            var mode = (CalcMode)value;
            _parent.Save(this, e => e with { CalcMode = mode }, () => new UpdateEmployeeRequest(CalcMode: mode));
        }
    }

    public bool IsSchedule => Line.CalcMode == CalcMode.Schedule;
    public string ScheduleText => _parent.ScheduleTextOf(Line);
    public bool HasFace => Line.HasFace;
    public IBrush FaceBrush => HasFace ? Faced : NoFace;
    public string FaceTip => Strings.FaceTip(HasFace);

    /// <summary>5.4: tarixi yo'q — o'chirish; bor — faqat nofaol (tugma bosilsa taklif).</summary>
    public bool CanDelete => !Line.HasHistory;

    public string SearchKey => Line.FullName + "\n" + Line.Note;

    [RelayCommand]
    private Task OpenSchedule() => _parent.OpenScheduleAsync(this);

    [RelayCommand]
    private Task Face() => _parent.FaceAsync(this);

    [RelayCommand]
    private Task Delete() => _parent.DeleteAsync(this);
}

/// <summary>
/// B2.2: Xodimlar ekrani (TZ 5.4) — ma'lumot serverdan. Excel kabi tahrir (Oylik jadvali bilan bir xil: optimistik, navbatli,
/// to'qnashuv oynasi), yangi xodim (tabel serverdan; ochiq oyga server qo'shadi), o'chirish yoki nofaol qilish
/// (EMPLOYEE_HAS_HISTORY), tarmoq, hisob usuli, jadval biriktirish, yuz (faqat rasm yuklash). Rahbar — faqat ko'rish.
/// </summary>
public sealed partial class EmployeesPageViewModel : ObservableObject
{
    private readonly IOylikApi _api;
    private readonly Func<IDialogs?> _dialogs;
    private readonly Func<DateOnly> _today;
    private readonly Dictionary<Guid, EmployeeRow> _byId = [];
    private List<EmployeeRow> _ordered = [];
    private Dictionary<Guid, ScheduleDto> _schedules = [];
    private List<PeriodDto> _periods = [];
    private IReadOnlyList<string>? _payModeChoices;
    private bool _settingsLoaded;
    private int _loadVersion;

    public EmployeesPageViewModel(IOylikApi api, UserRole role, Func<IDialogs?> dialogs, Func<DateOnly>? today = null)
    {
        _api = api;
        Role = role;
        _dialogs = dialogs;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        BranchFilters.Add(new BranchOption(null, Strings.BranchAll));
        _branchFilter = BranchFilters[0];
    }

    public UserRole Role { get; }
    public bool CanEdit => Role is UserRole.Admin or UserRole.Buxgalter;
    public bool IsReadOnly => !CanEdit;
    public bool ShortInputEnabled { get; private set; } = true;

    public ObservableCollection<EmployeeRow> Rows { get; } = [];

    /// <summary>Tarmoq filtri: null — barchasi; <see cref="Guid.Empty"/> — belgilanmagan.</summary>
    public ObservableCollection<BranchOption> BranchFilters { get; } = [];

    /// <summary>Qator katagidagi tanlovlar (bitta keshlangan ro'yxat — ComboBox tanlovi Refresh'da buzilmasin).</summary>
    public IReadOnlyList<BranchOption> BranchChoices { get; private set; } = [];

    public IReadOnlyList<string> PayModeChoices => _payModeChoices ??= [Strings.PayModeDaily, Strings.PayModeSchedule];

    [ObservableProperty] private EmployeeFilter _filter = EmployeeFilter.Active;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private BranchOption? _branchFilter;
    [ObservableProperty] private EmployeeRow? _selectedRow;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string _countActive = "";
    [ObservableProperty] private string _countInactive = "";

    public bool IsFilterActive => Filter == EmployeeFilter.Active;
    public bool IsFilterInactive => Filter == EmployeeFilter.Inactive;
    public bool IsFilterAll => Filter == EmployeeFilter.All;
    public bool HasBranches => BranchChoices.Count > 1;

    /// <summary>Yangi qator yaratildi — View Ism katagini tahrirga ochadi.</summary>
    public event Action<EmployeeRow>? EditNameRequested;

    public EmployeeRow? RowOf(Guid id) => _byId.GetValueOrDefault(id);

    // ---------- Yuklash ----------

    public async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            // Parallel: bitta-bitta navbat bilan ~1 s, birga — eng sekinining vaqti
            var settings = _settingsLoaded ? null : _api.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
            var employeesTask = _api.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true");
            var branchesTask = _api.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches);
            var schedulesTask = _api.GetAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules);
            var periodsTask = _api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods);
            await Task.WhenAll(new Task?[] { settings, employeesTask, branchesTask, schedulesTask, periodsTask }.OfType<Task>());
            var (employees, branches, schedules, periods) = (employeesTask.Result, branchesTask.Result, schedulesTask.Result, periodsTask.Result);
            if (version != _loadVersion)
                return;
            if (settings is not null)
            {
                ShortInputEnabled = settings.Result.QuickEntry;
                _settingsLoaded = true;
            }
            _schedules = schedules.ToDictionary(s => s.Id);
            _periods = periods;
            Apply(employees, branches);
            Error = null;
        }
        catch (ServerUnavailableException)
        {
            // qobiq qatlami
        }
        catch (ApiException ex)
        {
            if (version == _loadVersion)
                Error = V2Errors.Text(ex);
        }
    }

    /// <summary>Turtki: xodimlar/jadvallar/sozlamalar o'zgardi — joyida yangilanadi (tanlov, fokus, tahrirdagi katak saqlanadi).</summary>
    public Task OnNudge(SyncNudge nudge)
    {
        if (nudge.Topic is not (SyncTopic.Employees or SyncTopic.All or SyncTopic.Schedules or SyncTopic.Settings))
            return Task.CompletedTask;
        if (nudge.Topic == SyncTopic.Settings)
            _settingsLoaded = false;
        return LoadAsync();
    }

    private void Apply(IReadOnlyList<EmployeeV2Dto> employees, IReadOnlyList<BranchDto> branches)
    {
        RebuildBranches(branches);
        var ordered = new List<EmployeeRow>(employees.Count);
        foreach (var e in employees)
        {
            if (_byId.TryGetValue(e.Id, out var row))
                row.Accept(e);
            else
                _byId[e.Id] = row = new EmployeeRow(this, e);
            ordered.Add(row);
        }
        foreach (var gone in _byId.Keys.Except(employees.Select(e => e.Id)).ToList())
            _byId.Remove(gone);
        _ordered = ordered;
        BuildRows();
    }

    private void RebuildBranches(IReadOnlyList<BranchDto> branches)
    {
        var wanted = branches.OrderBy(b => b.SortOrder).ThenBy(b => b.Name, NameComparer.Instance).Select(b => new BranchOption(b.Id, b.Name)).ToList();
        if (!BranchChoices.Skip(1).SequenceEqual(wanted))
        {
            BranchChoices = [new BranchOption(Guid.Empty, Strings.BranchUnassigned), .. wanted];
            OnPropertyChanged(nameof(BranchChoices));
            OnPropertyChanged(nameof(HasBranches));
            var selected = BranchFilter?.Id;
            while (BranchFilters.Count > 1)
                BranchFilters.RemoveAt(1);
            foreach (var b in wanted)
                BranchFilters.Add(b);
            BranchFilters.Add(BranchChoices[0]);
            BranchFilter = BranchFilters.FirstOrDefault(b => b.Id == selected) ?? BranchFilters[0];
            foreach (var row in _ordered)
                row.RefreshAll();
        }
    }

    partial void OnFilterChanged(EmployeeFilter value)
    {
        OnPropertyChanged(nameof(IsFilterActive));
        OnPropertyChanged(nameof(IsFilterInactive));
        OnPropertyChanged(nameof(IsFilterAll));
        BuildRows();
    }

    partial void OnSearchTextChanged(string value) => BuildRows();
    partial void OnBranchFilterChanged(BranchOption? value) => BuildRows();

    [RelayCommand]
    private void SetFilter(EmployeeFilter filter) => Filter = filter;

    private bool MatchesBranch(EmployeeV2Dto e) => BranchFilter?.Id is not { } b || (e.BranchId ?? Guid.Empty) == b;

    private bool MatchesFilter(EmployeeV2Dto e) => Filter switch
    {
        EmployeeFilter.Active => e.IsActive,
        EmployeeFilter.Inactive => !e.IsActive,
        _ => true,
    };

    /// <summary>Ko'rinadigan qatorlar; ro'yxat o'zgarmagan bo'lsa to'plamga tegilmaydi (joriy katak va tahrir saqlanadi).</summary>
    private void BuildRows()
    {
        var search = SearchText.Trim();
        var visible = _ordered
            .Where(r => MatchesBranch(r.Line) && MatchesFilter(r.Line))
            .Where(r => search.Length == 0 || r.SearchKey.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        if (!Rows.SequenceEqual(visible))
        {
            var selected = SelectedRow;
            Rows.Clear();
            foreach (var row in visible)
                Rows.Add(row);
            SelectedRow = selected is not null && visible.Contains(selected) ? selected : Rows.FirstOrDefault();
        }
        for (int i = 0; i < visible.Count; i++)
            visible[i].No = i + 1;
        RefreshCounts();
    }

    private void RefreshCounts()
    {
        var inBranch = _ordered.Where(r => MatchesBranch(r.Line)).ToList();
        CountActive = $"{Strings.FilterActive} · {inBranch.Count(r => r.Line.IsActive)}";
        CountInactive = $"{Strings.FilterInactive} · {inBranch.Count(r => !r.Line.IsActive)}";
    }

    // ---------- Katak yozish (Oylik jadvali bilan bir xil) ----------

    internal void Save(EmployeeRow row, Func<EmployeeV2Dto, EmployeeV2Dto> optimistic, Func<UpdateEmployeeRequest> request, bool activeChanged = false)
    {
        if (!CanEdit)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(row.RefreshAll);
            return;
        }
        var edit = row.Push(optimistic);
        row.Tail = SendAfterAsync(row.Tail, row, edit, request, activeChanged);
    }

    private async Task SendAfterAsync(Task previous, EmployeeRow row, object edit, Func<UpdateEmployeeRequest> request, bool activeChanged)
    {
        await previous;
        try
        {
            row.Pop(edit, await _api.PatchAsync<EmployeeV2Dto>(ApiV2.Routes.Employee(row.Id), request() with { RowVersion = row.Confirmed.RowVersion }));
        }
        catch (ConflictException ex)
        {
            await ResolveConflictAsync(row, edit, request, ex);
        }
        catch (ServerUnavailableException)
        {
            row.Pop(edit, null);
            Error = Strings.SaveFailed(Strings.ServerMissingTitle);
        }
        catch (ApiException ex)
        {
            row.Pop(edit, null);
            Error = Strings.SaveFailed(V2Errors.Text(ex));
        }
        if (activeChanged)
            DropIfFilteredOut(row);
        RefreshCounts();
    }

    private async Task ResolveConflictAsync(EmployeeRow row, object edit, Func<UpdateEmployeeRequest> request, ConflictException ex)
    {
        if (ex.CurrentAs<EmployeeV2Dto>() is not { } current)
        {
            row.Pop(edit, null);
            await LoadAsync();
            return;
        }
        row.Accept(current);
        var values = Strings.EmployeeValues(current.FullName, NumberText.Money(current.MonthlySalary), NumberText.Money(current.DailyRate),
            current.IsActive ? Strings.IsActive : Strings.IsInactive);
        var choice = _dialogs() is { } dialogs
            ? await dialogs.ChooseAsync(Strings.ConflictTitle, Strings.ConflictMessage(current.FullName, values), Strings.ConflictKeepTheirs, Strings.ConflictApplyMine)
            : 0;
        if (choice != 1)
        {
            row.Pop(edit, current);
            return;
        }
        try
        {
            row.Pop(edit, await _api.PatchAsync<EmployeeV2Dto>(ApiV2.Routes.Employee(row.Id), request() with { RowVersion = current.RowVersion }));
        }
        catch (ApiException again)
        {
            row.Pop(edit, null);
            Error = Strings.SaveFailed(V2Errors.Text(again));
            await LoadAsync();
        }
    }

    /// <summary>«Faol» o'zgardi va filtrga endi mos emas — qator ro'yxatdan chiqadi, tanlov qo'shnisiga.</summary>
    private void DropIfFilteredOut(EmployeeRow row)
    {
        var i = Rows.IndexOf(row);
        if (i < 0 || MatchesFilter(row.Line))
            return;
        SelectedRow = i + 1 < Rows.Count ? Rows[i + 1] : i > 0 ? Rows[i - 1] : null;
        BuildRows();
    }

    internal void Reject(EmployeeRow row, string message)
    {
        Error = message;
        Avalonia.Threading.Dispatcher.UIThread.Post(row.RefreshAll);
    }

    public Task WhenSavedAsync() => Task.WhenAll(_byId.Values.Select(r => r.Tail));

    // ---------- Amallar ----------

    /// <summary>«+ Yangi xodim»: tabel serverdan, filtrdagi tarmoq; server ochiq oylarga qator qo'shadi (Oylik ekrani — turtki bilan).</summary>
    [RelayCommand]
    public async Task NewEmployeeAsync()
    {
        if (!CanEdit)
            return;
        var branch = BranchFilter?.Id is { } b && b != Guid.Empty ? b : (Guid?)null;
        EmployeeV2Dto? created = null;
        if (!await RunAsync(async () => created = await _api.PostAsync<EmployeeV2Dto>(ApiV2.Routes.Employees,
                new CreateEmployeeRequest(Strings.NewEmployeeTitle, BranchId: branch))))
            return;
        if (Filter == EmployeeFilter.Inactive)
            Filter = EmployeeFilter.Active;
        SearchText = "";
        await LoadAsync();
        if (RowOf(created!.Id) is { } row)
        {
            SelectedRow = row;
            EditNameRequested?.Invoke(row);
        }
    }

    /// <summary>5.4: tarixsiz — tasdiq bilan o'chiriladi; tarixi bor (yoki server EMPLOYEE_HAS_HISTORY) — «Nofaol qilish» taklifi.</summary>
    public async Task DeleteAsync(EmployeeRow row)
    {
        if (!CanEdit || _dialogs() is not { } dialogs)
            return;
        SelectedRow = row;
        await row.Tail;
        if (row.Line.HasHistory)
        {
            await OfferInactiveAsync(row, dialogs);
            return;
        }
        if (!await dialogs.ConfirmAsync(Strings.ConfirmDeleteEmployee(row.Name), defaultNo: true))
            return;
        try
        {
            await _api.DeleteAsync(ApiV2.Routes.Employee(row.Id));
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.EmployeeHasHistory)
        {
            await OfferInactiveAsync(row, dialogs);
            return;
        }
        catch (ServerUnavailableException)
        {
            return;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
            return;
        }
        var i = Rows.IndexOf(row);
        SelectedRow = i >= 0 && i + 1 < Rows.Count ? Rows[i + 1] : i > 0 ? Rows[i - 1] : null;
        await LoadAsync();
    }

    private async Task OfferInactiveAsync(EmployeeRow row, IDialogs dialogs)
    {
        if (!row.Line.IsActive)
        {
            Error = Strings.DeleteBlocked;
            return;
        }
        if (await dialogs.ChooseAsync(row.Name, Strings.DeleteBlocked, Strings.MakeInactive, Strings.Cancel) == 0)
            row.IsActive = false;
    }

    /// <summary>Yuz: faqat rasm yuklash (JPEG/PNG → siqilgan JPEG ≤ 1 MB); bor bo'lsa — ko'rish / almashtirish / o'chirish.</summary>
    public async Task FaceAsync(EmployeeRow row)
    {
        if (_dialogs() is not { } dialogs)
            return;
        SelectedRow = row;
        var title = Strings.FaceTitle(row.Name);
        if (!row.HasFace)
        {
            if (CanEdit && await dialogs.ChooseAsync(title, Strings.FaceNonePrompt, Strings.TerminalFaceUpload, Strings.Cancel) == 0)
                await UploadFaceAsync(row, dialogs);
            return;
        }
        string[] options = CanEdit ? [Strings.FaceShow, Strings.TerminalFaceUpload, Strings.FaceRemove, Strings.Cancel] : [Strings.FaceShow, Strings.Cancel];
        switch (await dialogs.ChooseAsync(title, Strings.FaceHasPrompt, options))
        {
            case 0:
                byte[]? jpeg = null;
                if (await RunAsync(async () => jpeg = await _api.GetBytesAsync(ApiV2.Routes.EmployeeFace(row.Id))) && jpeg is { Length: > 0 })
                    await dialogs.ShowImageAsync(title, jpeg);
                break;
            case 1 when CanEdit:
                await UploadFaceAsync(row, dialogs);
                break;
            case 2 when CanEdit:
                if (await dialogs.ConfirmAsync(Strings.ConfirmFaceRemove(row.Name), defaultNo: true)
                    && await RunAsync(() => _api.DeleteAsync(ApiV2.Routes.EmployeeFace(row.Id))))
                    await LoadAsync();
                break;
        }
    }

    private async Task UploadFaceAsync(EmployeeRow row, IDialogs dialogs)
    {
        if (await dialogs.PickImageAsync() is not { } path)
            return;
        byte[] jpeg;
        try
        {
            jpeg = FacePhoto.Prepare(await File.ReadAllBytesAsync(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Error = Strings.ImageUnreadable;
            return;
        }
        if (await RunAsync(() => _api.PutBytesAsync(ApiV2.Routes.EmployeeFace(row.Id), jpeg, "image/jpeg")))
            await LoadAsync();
    }

    /// <summary>H9: jadval biriktirish (sanadan; navbatli — birinchi ish kuni).</summary>
    public async Task OpenScheduleAsync(EmployeeRow row)
    {
        if (!CanEdit || _dialogs() is not { } dialogs)
            return;
        SelectedRow = row;
        await row.Tail;
        var vm = new V2AssignScheduleViewModel(_api, row, _schedules.Values.ToList(), DefaultFrom(row.Line), _today());
        await dialogs.ShowDialogAsync(new V2AssignScheduleWindow { DataContext = vm });
        if (vm.Result is { } updated)
            row.Accept(updated);
    }

    /// <summary>Birinchi biriktirish — eng erta ochiq oy boshidan (joriy oydan keyinga surilmaydi), keyingilari — bugundan.</summary>
    public DateOnly DefaultFrom(EmployeeV2Dto employee)
    {
        var today = _today();
        if (employee.ScheduleId is not null)
            return today;
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        return _periods.Where(p => p.Status == Contracts.V2.PeriodStatus.Open).Select(p => new DateOnly(p.Year, p.Month, 1))
            .Where(d => d < monthStart).DefaultIfEmpty(monthStart).Min();
    }

    internal string ScheduleTextOf(EmployeeV2Dto e) =>
        e.ScheduleId is { } id && _schedules.TryGetValue(id, out var s) ? Strings.ScheduleName(V2Schedules.ToDomain(s))
        : CanEdit ? Strings.ScheduleChoose : Strings.ScheduleNone;

    private async Task<bool> RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            Error = null;
            return true;
        }
        catch (ServerUnavailableException)
        {
            return false;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
            return false;
        }
    }

    [RelayCommand]
    private void DismissError() => Error = null;

    public void RefreshTexts()
    {
        _payModeChoices = null;
        OnPropertyChanged(nameof(PayModeChoices));
        BranchFilters[0] = new BranchOption(null, Strings.BranchAll);
        if (BranchChoices.Count > 0)
        {
            BranchChoices = [new BranchOption(Guid.Empty, Strings.BranchUnassigned), .. BranchChoices.Skip(1)];
            OnPropertyChanged(nameof(BranchChoices));
            BranchFilters[^1] = BranchChoices[0];
        }
        if (BranchFilter?.Id is null)
            BranchFilter = BranchFilters[0];
        foreach (var row in _ordered)
            row.RefreshAll();
        RefreshCounts();
    }
}

/// <summary>Server jadvali → Core <see cref="WorkSchedule"/> (nom/tavsif matnlari Strings'da shu tur bo'yicha).</summary>
public static class V2Schedules
{
    public static WorkSchedule ToDomain(ScheduleDto s) => new()
    {
        Id = s.Id,
        Name = s.Name,
        Kind = s.Kind == Contracts.V2.ScheduleKind.Cycle ? Core.Domain.ScheduleKind.Cycle : Core.Domain.ScheduleKind.Weekly,
        StartTime = TimeOnly.TryParseExact(s.Start, "HH:mm", out var start) ? start : new TimeOnly(8, 0),
        DurationMinutes = s.DurationMinutes,
        BreakMinutes = s.BreakMinutes,
        WeekDays = s.WeekDays.Aggregate(0, (bits, d) => bits | WorkSchedule.Bit((DayOfWeek)(d % 7))),
        CycleWorkDays = s.WorkDays,
        CycleOffDays = s.OffDays,
    };
}
