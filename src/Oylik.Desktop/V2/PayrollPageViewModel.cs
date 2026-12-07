using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.Services.Payslips;
using Oylik.Desktop.Views;
using UserRole = Oylik.Contracts.V2.UserRole;
using CalcMode = Oylik.Contracts.V2.CalcMode;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;

namespace Oylik.Desktop.V2;

/// <summary>Tarmoq filtri varianti; <see cref="Id"/> null — barchasi.</summary>
public sealed record BranchOption(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// B2.1: Oylik ekrani (TZ 5.2) — ma'lumot serverdan (<see cref="ApiV2.Routes.Period"/>), hisob serverda (R1–R11).
/// Katak yozish optimistik: qiymat darhol ko'rinadi, PATCH xatosida qaytariladi; bir qatorning yozuvlari navbat bilan
/// (RowVersion zanjiri). To'qnashuv (409) — oyna: hozirgisi qoladi yoki meniki qayta yoziladi. Turtki (Payroll, PeriodId) —
/// qatorlar joyida yangilanadi (o'sha qator obyektlari: tanlov, fokus va tahrirdagi katak saqlanadi).
/// </summary>
public sealed partial class PayrollPageViewModel : ObservableObject
{
    /// <summary>Server <c>PayrollEndpoints.UnconfirmedEventsWarning</c> — «UNCONFIRMED_EVENTS:soni».</summary>
    public const string UnconfirmedWarning = "UNCONFIRMED_EVENTS";

    private readonly IOylikApi _api;
    private readonly Func<IDialogs?> _dialogs;
    private readonly Action<V2Page>? _navigate;
    private readonly Func<DateOnly> _today;
    private readonly Dictionary<Guid, PayrollLineRow> _byEmployee = [];
    private List<PayrollLineRow> _ordered = [];
    private List<PeriodDto> _periods = [];
    private PayrollPageDto? _page;
    private bool _settingsLoaded;
    private int _daysInMonth = 30;
    private int _loadVersion;

    public PayrollPageViewModel(IOylikApi api, UserRole role, Func<IDialogs?> dialogs, Action<V2Page>? navigate = null, Func<DateOnly>? today = null)
    {
        _api = api;
        Role = role;
        _dialogs = dialogs;
        _navigate = navigate;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        BranchOptions.Add(new BranchOption(null, Strings.BranchAll));
        _branch = BranchOptions[0];
    }

    public UserRole Role { get; }

    /// <summary>Tahrir: Admin va Buxgalter (Rahbar — faqat ko'rish).</summary>
    public bool CanEdit => Role is UserRole.Admin or UserRole.Buxgalter;

    /// <summary>Yopish / qayta ochish — faqat Admin (server Closers).</summary>
    public bool CanClose => Role == UserRole.Admin;

    /// <summary>Qisqa kiritish (5 → 5 000 000) — server sozlamasi.</summary>
    public bool ShortInputEnabled { get; private set; } = true;

    public ObservableCollection<PayrollLineRow> Rows { get; } = [];

    /// <summary>B4 (2c): ochiq oyda qatori yo'q faol xodimlar — «Xodim qo'shish» menyusi.</summary>
    public ObservableCollection<MissingEmployeeOption> MissingEmployees { get; } = [];

    public bool HasMissingEmployees => CanEditOpen && MissingEmployees.Count > 0;
    public ObservableCollection<BranchOption> BranchOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPeriod), nameof(HasNoPeriod), nameof(IsOpen), nameof(IsClosed), nameof(IsGridReadOnly), nameof(MonthLabel),
        nameof(ClosedAtText), nameof(HasPeriodAction), nameof(PeriodActionText), nameof(CanReopen), nameof(CanEditOpen))]
    [NotifyCanExecuteChangedFor(nameof(PrevMonthCommand), nameof(NextMonthCommand))]
    private PeriodDto? _period;

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private BranchOption? _branch;
    [ObservableProperty] private PayrollLineRow? _selectedRow;
    [ObservableProperty] private string? _error;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasNoPeriod))] private bool _isLoaded;

    [ObservableProperty] private string _sumCount = "0";
    [ObservableProperty] private string _sumDays = "0";
    [ObservableProperty] private string _sumHours = "";
    [ObservableProperty] private bool _hasScheduleRows;
    [ObservableProperty] private string _sumTotal = "0";
    [ObservableProperty] private string _sumAdvance = "0";
    [ObservableProperty] private string _sumRemainder = "0";
    [ObservableProperty] private bool _sumNegative;
    [ObservableProperty] private bool _hasAttendance;

    public bool HasPeriod => Period is not null;
    public bool HasNoPeriod => IsLoaded && Period is null;
    public bool IsOpen => Period is { Status: PeriodStatus.Open };
    public bool IsClosed => Period is { Status: PeriodStatus.Closed };
    public bool IsGridReadOnly => !CanEdit || !IsOpen;
    public bool CanEditOpen => CanEdit && IsOpen;
    public bool HasBranches => BranchOptions.Count > 2;
    public MonthKey? Key => Period is { } p ? new MonthKey(p.Year, p.Month) : null;
    public string MonthLabel => Key is { } k ? Strings.MonthLabel(k) : "";
    public string ClosedAtText => Period?.ClosedAt is { } at ? Strings.ClosedAt(at) : "";
    private bool IsLatest => Period is { } p && !_periods.Any(x => (x.Year, x.Month).CompareTo((p.Year, p.Month)) > 0);

    /// <summary>R5: ochiq oy — «Oyni yopish» (Admin); yopiq oxirgi oy — «Yangi oy» (tahrir ruxsati).</summary>
    public bool HasPeriodAction => IsOpen ? CanClose : IsClosed && IsLatest && CanEdit;
    public string PeriodActionText => IsOpen ? Strings.ClosePeriod : Strings.NewPeriod;
    public bool CanReopen => IsClosed && CanClose;

    /// <summary>Qator bo'yicha (filtrsiz) — testlar va turtki uchun.</summary>
    public PayrollLineRow? RowOf(Guid employeeId) => _byEmployee.GetValueOrDefault(employeeId);

    // ---------- Yuklash ----------

    /// <summary>Sahifani serverdan o'qish. <paramref name="periodId"/> null — joriy oy (yoki ochiq oy / oxirgisi).</summary>
    public async Task LoadAsync(Guid? periodId = null)
    {
        var version = ++_loadVersion;
        try
        {
            if (!_settingsLoaded)
            {
                var settings = await _api.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
                ShortInputEnabled = settings.QuickEntry;
                _daysInMonth = settings.DaysInMonth;
                _settingsLoaded = true;
            }
            var periods = await _api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods);
            var id = periodId ?? (Period is { } current && periods.Any(p => p.Id == current.Id) ? current.Id : Pick(periods));
            var page = id is { } pid ? await _api.GetAsync<PayrollPageDto>(ApiV2.Routes.Period(pid)) : null;
            var active = CanEdit && page?.Period.Status == PeriodStatus.Open
                ? await _api.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees)
                : [];
            if (version != _loadVersion)
                return; // keyinroq boshlangan yuklash yutdi
            _periods = periods;
            Apply(page);
            RebuildMissing(page, active);
            Error = null;
        }
        catch (ServerUnavailableException)
        {
            // Qobiq «Server yo'q» qatlamini ko'rsatadi; ekran holati saqlanadi
        }
        catch (ApiException ex)
        {
            if (version == _loadVersion)
                Error = V2Errors.Text(ex, Key);
        }
        finally
        {
            if (version == _loadVersion)
                IsLoaded = true;
        }
    }

    /// <summary>R5: ochiq oy (bitta) — u; aks holda eng oxirgisi.</summary>
    private static Guid? Pick(IReadOnlyList<PeriodDto> periods) =>
        (periods.Where(p => p.Status == PeriodStatus.Open).OrderBy(p => (p.Year, p.Month)).FirstOrDefault()
         ?? periods.OrderByDescending(p => (p.Year, p.Month)).FirstOrDefault())?.Id;

    /// <summary>Turtki: shu oy (yoki oy ko'rsatilmagan) — qayta o'qiladi, tahrirdagi katak va tanlov saqlanadi.</summary>
    public Task OnNudge(SyncNudge nudge)
    {
        if (nudge.Topic is not (SyncTopic.Payroll or SyncTopic.All or SyncTopic.Employees or SyncTopic.Settings))
            return Task.CompletedTask;
        if (nudge.Topic == SyncTopic.Payroll && nudge.Id is { } id && Period is { } p && id != p.Id && !(_page?.Next?.Id == id || _page?.Previous?.Id == id))
            return Task.CompletedTask; // boshqa oy (qo'shnisi ◀ ▶ uchun muhim)
        if (nudge.Topic == SyncTopic.Settings)
            _settingsLoaded = false;
        return LoadAsync();
    }

    private void Apply(PayrollPageDto? page)
    {
        var periodChanged = page?.Period.Id != _page?.Period.Id;
        _page = page;
        if (page is null)
        {
            _byEmployee.Clear();
            _ordered = [];
            Period = null;
            RebuildBranches([]);
            BuildRows();
            return;
        }
        if (periodChanged)
        {
            _byEmployee.Clear();
            SelectedRow = null;
        }
        var ordered = new List<PayrollLineRow>(page.Lines.Count);
        foreach (var line in page.Lines)
        {
            if (_byEmployee.TryGetValue(line.EmployeeId, out var row))
                row.Accept(line); // yozuv navbatda bo'lsa — o'z javobi yangilaydi (optimistik qiymat yo'qolmaydi)
            else
                _byEmployee[line.EmployeeId] = row = new PayrollLineRow(this, line);
            ordered.Add(row);
        }
        foreach (var gone in _byEmployee.Keys.Except(page.Lines.Select(l => l.EmployeeId)).ToList())
            _byEmployee.Remove(gone);
        _ordered = ordered;
        Period = page.Period;
        RebuildBranches(page.Branches);
        foreach (var row in _ordered)
            row.RefreshAll();
        BuildRows();
        OnPropertyChanged(nameof(HasPeriodAction));
        PrevMonthCommand.NotifyCanExecuteChanged();
        NextMonthCommand.NotifyCanExecuteChanged();
    }

    private void RebuildBranches(IReadOnlyList<BranchDto> branches)
    {
        var selected = Branch?.Id;
        var wanted = branches.Select(b => new BranchOption(b.Id, b.Name)).ToList();
        if (!BranchOptions.Skip(1).SequenceEqual(wanted))
        {
            while (BranchOptions.Count > 1)
                BranchOptions.RemoveAt(1);
            foreach (var b in wanted)
                BranchOptions.Add(b);
            Branch = BranchOptions.FirstOrDefault(b => b.Id == selected) ?? BranchOptions[0];
        }
        OnPropertyChanged(nameof(HasBranches));
    }

    partial void OnSearchTextChanged(string value) => BuildRows();
    partial void OnBranchChanged(BranchOption? value) => BuildRows();

    /// <summary>
    /// Ko'rinadigan qatorlar (tarmoq + qidiruv). Ro'yxat o'zgarmagan bo'lsa to'plamga tegilmaydi — DataGrid joriy katagi va
    /// tahrir TextBox'i saqlanadi.
    /// </summary>
    private void BuildRows()
    {
        var search = SearchText.Trim();
        var visible = _ordered
            .Where(r => Branch?.Id is not { } b || r.Line.BranchId == b)
            .Where(r => search.Length == 0 || r.SearchKey.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        if (!Rows.SequenceEqual(visible))
        {
            var selected = SelectedRow;
            Rows.Clear();
            foreach (var row in visible)
                Rows.Add(row);
            SelectedRow = selected is not null && visible.Contains(selected) ? selected : null;
        }
        for (int i = 0; i < visible.Count; i++)
            visible[i].No = i + 1;
        RefreshSummary();
    }

    /// <summary>Xulosa va JAMI — ko'rinadigan qatorlar bo'yicha (filtr bilan).</summary>
    public void RefreshSummary()
    {
        var lines = Rows.Select(r => r.Line).ToList();
        SumCount = lines.Count.ToString();
        SumDays = NumberText.Days(lines.Where(l => l.CalcMode != CalcMode.Schedule).Sum(l => l.DaysWorked));
        var schedule = lines.Where(l => l.CalcMode == CalcMode.Schedule).ToList();
        HasScheduleRows = schedule.Count > 0;
        SumHours = Strings.HoursMinutes(schedule.Sum(l => l.WorkedMinutes ?? 0));
        SumTotal = NumberText.Money(lines.Sum(l => l.Total));
        SumAdvance = NumberText.Money(lines.Sum(l => l.AdvanceTotal));
        var remainder = lines.Sum(l => l.Remainder);
        SumRemainder = NumberText.Money(remainder);
        SumNegative = remainder < 0;
        HasAttendance = _ordered.Any(r => r.HasAttendanceHint);
        CopyAllAttendanceCommand.NotifyCanExecuteChanged();
    }

    // ---------- Katak yozish ----------

    /// <summary>
    /// Optimistik yozish: <paramref name="optimistic"/> darhol ko'rinadi; so'rov shu qatorning oldingi yozuvi tugagach
    /// (oxirgi tasdiqlangan RowVersion bilan) yuboriladi. Xato — o'zgarish qaytariladi va sababi ko'rsatiladi.
    /// </summary>
    internal void Save(PayrollLineRow row, Func<PayrollLineDto, PayrollLineDto> optimistic, Func<UpdateLineRequest> request)
    {
        if (IsGridReadOnly || Period is not { } period)
        {
            row.RefreshAll();
            return;
        }
        var edit = row.Push(optimistic);
        RefreshSummary();
        row.Tail = SendAfterAsync(row.Tail, row, period.Id, edit, request);
    }

    private async Task SendAfterAsync(Task previous, PayrollLineRow row, Guid periodId, object edit, Func<UpdateLineRequest> request)
    {
        await previous;
        try
        {
            var res = await _api.PatchAsync<LineUpdateResponse>(ApiV2.Routes.Line(periodId, row.EmployeeId),
                request() with { RowVersion = row.Confirmed.RowVersion });
            row.Pop(edit, res.Line);
        }
        catch (ConflictException ex)
        {
            await ResolveConflictAsync(row, periodId, edit, request, ex);
        }
        catch (PeriodClosedException ex)
        {
            row.Pop(edit, null);
            Error = V2Errors.Text(ex, Key);
            await LoadAsync();
        }
        catch (ServerUnavailableException)
        {
            row.Pop(edit, null);
            Error = Strings.SaveFailed(Strings.ServerMissingTitle);
        }
        catch (ApiException ex)
        {
            row.Pop(edit, null);
            Error = Strings.SaveFailed(V2Errors.Text(ex, Key));
        }
        RefreshSummary();
    }

    /// <summary>409 ROW_CONFLICT: qatorni boshqa joyda o'zgartirishdi — hozirgi qiymat ko'rsatiladi; tanlov: hozirgisi qoladi / meniki yoziladi.</summary>
    private async Task ResolveConflictAsync(PayrollLineRow row, Guid periodId, object edit, Func<UpdateLineRequest> request, ConflictException ex)
    {
        var current = ex.CurrentAs<LineUpdateResponse>()?.Line;
        if (current is null)
        {
            row.Pop(edit, null);
            await LoadAsync();
            return;
        }
        row.Accept(current); // ko'rinishda — hozirgi server qiymati ustiga mening o'zgarishim (hali navbatda)
        var values = Strings.LineValues(NumberText.Money(current.MonthlySalary), NumberText.Money(current.DailyRate), NumberText.Days(current.DaysWorked));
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
            var res = await _api.PatchAsync<LineUpdateResponse>(ApiV2.Routes.Line(periodId, row.EmployeeId), request() with { RowVersion = current.RowVersion });
            row.Pop(edit, res.Line);
        }
        catch (ApiException again)
        {
            row.Pop(edit, null);
            Error = Strings.SaveFailed(V2Errors.Text(again, Key));
            await LoadAsync();
        }
    }

    /// <summary>Noto'g'ri kiritish — xabar; qiymat qaytadi.</summary>
    internal void Reject(PayrollLineRow row, string message)
    {
        Error = message;
        Avalonia.Threading.Dispatcher.UIThread.Post(row.RefreshAll);
    }

    /// <summary>Hamma yozuvlar tugaguncha kutish (testlar, oy almashishi).</summary>
    public Task WhenSavedAsync() => Task.WhenAll(_byEmployee.Values.Select(r => r.Tail));

    // ---------- Oylar ----------

    private bool CanPrev() => _page?.Previous is not null;
    private bool CanNext() => _page?.Next is not null;

    [RelayCommand(CanExecute = nameof(CanPrev))]
    private Task PrevMonth() => _page?.Previous is { } p ? SwitchAsync(p.Id) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanNext))]
    private Task NextMonth() => _page?.Next is { } p ? SwitchAsync(p.Id) : Task.CompletedTask;

    private async Task SwitchAsync(Guid id)
    {
        await WhenSavedAsync();
        await LoadAsync(id);
    }

    [RelayCommand]
    private Task PeriodAction() => IsOpen ? ClosePeriodAsync() : NewPeriodAsync();

    /// <summary>R6 + H11: tasdiq; tasdiqlanmagan voqealar bo'lsa — [Ro'yxatga o'tish] [Baribir yopish] [Bekor qilish].</summary>
    public async Task ClosePeriodAsync()
    {
        if (!CanClose || Period is not { Status: PeriodStatus.Open } period || _dialogs() is not { } dialogs)
            return;
        await WhenSavedAsync();
        var month = Strings.Month(new MonthKey(period.Year, period.Month));
        var debtors = _ordered.Count(r => r.Line.Remainder < 0);
        if (!await dialogs.ConfirmAsync(Strings.ConfirmCloseV2(month, debtors), Strings.ClosePeriod, Strings.Cancel))
            return;
        if (!await RunAsync(async () =>
            {
                var res = await _api.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest());
                if (UnconfirmedCount(res.Warnings) is not { } count)
                    return;
                var choice = await dialogs.ChooseAsync(Strings.UnconfirmedTitle, Strings.UnconfirmedMessage(count, month),
                    Strings.GoToList, Strings.CloseAnyway, Strings.Cancel);
                if (choice == 0)
                    _navigate?.Invoke(V2Page.Attendance);
                if (choice == 1)
                    await _api.PostAsync<ClosePeriodResponse>(ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(Force: true));
            }))
            return;
        await LoadAsync(period.Id);
    }

    public static int? UnconfirmedCount(IReadOnlyList<string> warnings) =>
        warnings.Select(w => w.Split(':')).Where(p => p.Length == 2 && p[0] == UnconfirmedWarning && int.TryParse(p[1], out _))
            .Select(p => (int?)int.Parse(p[1])).FirstOrDefault();

    /// <summary>R5: yopiq oxirgi oydan keyingi oy (ochiq oy bo'lsa — server PERIOD_OPEN_EXISTS).</summary>
    public async Task NewPeriodAsync()
    {
        if (!CanEdit || Period is not { Status: PeriodStatus.Closed } || _dialogs() is not { } dialogs)
            return;
        var last = _periods.OrderByDescending(p => (p.Year, p.Month)).First();
        var next = new MonthKey(last.Year, last.Month).Next();
        if (!await dialogs.ConfirmAsync(Strings.ConfirmNewPeriod(Strings.Month(next)), Strings.NewPeriod, Strings.Cancel))
            return;
        PeriodDto? created = null;
        if (await RunAsync(async () => created = await _api.PostAsync<PeriodDto>(ApiV2.Routes.Periods, new CreatePeriodRequest(next.Year, next.Month))))
            await LoadAsync(created!.Id);
    }

    /// <summary>R8: shu oy va keyingi yopiq oylar zanjiri qayta ochiladi (tasdiq bilan).</summary>
    [RelayCommand]
    public async Task ReopenAsync()
    {
        if (!CanReopen || Period is not { } period || _dialogs() is not { } dialogs)
            return;
        var key = new MonthKey(period.Year, period.Month);
        var later = _periods.Where(p => p.Status == PeriodStatus.Closed && (p.Year, p.Month).CompareTo((period.Year, period.Month)) > 0)
            .Select(p => new MonthKey(p.Year, p.Month)).OrderBy(k => k).ToList();
        if (!await dialogs.ConfirmAsync(Strings.ConfirmReopen(Strings.Month(key), Strings.ReopenLaterMonths(later)), Strings.ReopenPeriod, Strings.Cancel))
            return;
        if (await RunAsync(() => _api.PostAsync<List<PeriodDto>>(ApiV2.Routes.ReopenPeriod(period.Id), null)))
            await LoadAsync(period.Id);
    }

    // ---------- Qator amallari ----------

    private void RebuildMissing(PayrollPageDto? page, IReadOnlyList<EmployeeV2Dto> active)
    {
        var inMonth = page?.Lines.Select(l => l.EmployeeId).ToHashSet() ?? [];
        MissingEmployees.Clear();
        foreach (var e in active.Where(e => e.IsActive && !inMonth.Contains(e.Id)).OrderBy(e => e.FullName, Core.Domain.NameComparer.Instance))
            MissingEmployees.Add(new MissingEmployeeOption(e.Id, e.FullName, AddLineCommand));
        OnPropertyChanged(nameof(HasMissingEmployees));
    }

    /// <summary>B4 (2c): faol xodim ochiq oyga (serverda POST …/lines/{employeeId}).</summary>
    [RelayCommand]
    public async Task AddLineAsync(Guid employeeId)
    {
        if (!CanEditOpen || Period is not { } period)
            return;
        if (await RunAsync(() => _api.PostAsync<LineUpdateResponse>(ApiV2.Routes.Line(period.Id, employeeId), new { })))
            await LoadAsync(period.Id);
    }

    /// <summary>R10: kun 0 va avanssiz qator oydan olib tashlanadi (aks holda LINE_NOT_EMPTY).</summary>
    [RelayCommand]
    public async Task RemoveLineAsync(PayrollLineRow? row)
    {
        if (row is null || !CanEditOpen || Period is not { } period || _dialogs() is not { } dialogs)
            return;
        if (!await dialogs.ConfirmAsync(Strings.ConfirmRemoveLine(row.Name, Strings.Month(Key!.Value)), defaultNo: true))
            return;
        await row.Tail;
        if (await RunAsync(() => _api.DeleteAsync(ApiV2.Routes.Line(period.Id, row.EmployeeId))))
            await LoadAsync(period.Id);
    }

    /// <summary>Oxirgi eksport natijasi (fayl nomi) — holat qatori uchun.</summary>
    [ObservableProperty] private string? _info;

    /// <summary>
    /// TZ 5.8 (hamma o'quvchi rol): serverdan <see cref="ExportDto"/>, fayl desktopda (<see cref="Client.Excel.ExcelExporter"/>);
    /// joriy tarmoq filtri bo'yicha, fayl nomida tarmoq. Jadvalli qator — Жами qiymat + izoh (H13.9).
    /// </summary>
    [RelayCommand]
    public async Task ExportExcelAsync()
    {
        if (Period is not { } period || Key is not { } key || _dialogs() is not { } dialogs)
            return;
        var name = Client.Excel.ExcelExporter.DefaultFileName(key);
        var branch = Branch is { Id: not null } b ? b.Name : null;
        if (branch is not null)
            name = $"{Path.GetFileNameWithoutExtension(name)} - {SafeFileName(Strings.BranchName(branch))}.xlsx";
        if (await dialogs.PickSaveExcelAsync(name) is not { } path)
            return;
        ExportDto? export = null;
        if (!await RunAsync(async () => export = await _api.GetAsync<ExportDto>(ApiV2.Routes.Export(period.Id))))
            return;
        try
        {
            var rows = export!.Rows.Where(r => branch is null || r.BranchName == branch);
            Client.Excel.ExcelExporter.Export(rows, path, Strings.ExcelScheduleCommentV2);
            Error = null;
            Info = Strings.Exported(Path.GetFileName(path));
        }
        catch (IOException ex)
        {
            Error = Strings.ExportFailed(ex.Message);
        }
    }

    private static string SafeFileName(string text) =>
        string.Concat(text.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    /// <summary>Testlar uchun: PDF oldindan ko'rish oynasi o'rniga (sarlavha, varaqalar, vedomost, fayl nomi).</summary>
    public Func<string, IReadOnlyList<PayslipModel>, PayrollSheetModel?, string, Task>? PdfViewer { get; set; }

    /// <summary>TZ 5.11 (hamma o'quvchi rol): bitta xodimning hisob varaqasi — serverdan (<c>sheet?employeeId=</c>), PDF desktopda.</summary>
    [RelayCommand]
    public async Task ShowPayslipAsync(PayrollLineRow? row)
    {
        row ??= SelectedRow;
        if (Period is not { } period || row is null)
            return;
        PaySheetDto? sheet = null;
        if (!await RunAsync(async () => sheet = await _api.GetAsync<PaySheetDto>($"{ApiV2.Routes.Sheet(period.Id)}?employeeId={row.EmployeeId}"))
            || sheet!.Rows.FirstOrDefault(r => r.EmployeeId == row.EmployeeId) is not { } line)
            return;
        var model = V2Payslips.Payslip(sheet, line, _daysInMonth, DateTimeOffset.Now);
        await ShowPdfAsync($"{Strings.Payslip} · {line.FullName}", [model], null, Strings.PdfFileName(model.Month, line.FullName, model.TabelNo));
    }

    /// <summary>TZ 5.11: umumiy vedomost (imzo ustuni) — joriy tarmoq filtri bo'yicha, server tartibida.</summary>
    [RelayCommand]
    public async Task ShowSheetAsync()
    {
        if (Period is not { } period)
            return;
        PaySheetDto? sheet = null;
        if (!await RunAsync(async () => sheet = await _api.GetAsync<PaySheetDto>(ApiV2.Routes.Sheet(period.Id))))
            return;
        var branch = Branch is { Id: not null } b ? b.Name : null;
        var rows = sheet!.Rows.Where(r => branch is null || r.BranchName == branch).ToList();
        if (rows.Count == 0)
            return;
        var label = branch is null ? null : Strings.BranchName(branch);
        var model = V2Payslips.Sheet(sheet, rows, label, DateTimeOffset.Now);
        await ShowPdfAsync(Strings.PayrollSheet, [], model, Strings.PdfSheetFileName(model.Month, label is null ? null : SafeFileName(label)));
    }

    private async Task ShowPdfAsync(string title, IReadOnlyList<PayslipModel> slips, PayrollSheetModel? sheet, string fileName)
    {
        if (PdfViewer is { } viewer)
            await viewer(title, slips, sheet, fileName);
        else if (_dialogs() is { } dialogs)
            await dialogs.ShowDialogAsync(new PayslipPreviewWindow(title, slips, sheet, new MonthKey(Period!.Year, Period.Month), fileName));
    }

    /// <summary>Testlar uchun: «Excel'dan import» oynasi o'rniga.</summary>
    public Func<V2ImportViewModel, Task>? ImportEditor { get; set; }

    /// <summary>TZ 5.7 (Admin/Buxgalter): import oynasi; oy sifatida import bo'lsa — shu oy ochiladi.</summary>
    [RelayCommand]
    public async Task ImportExcelAsync()
    {
        if (!CanEdit)
            return;
        var vm = new V2ImportViewModel(_api, _dialogs, Key);
        await vm.LoadAsync();
        if (ImportEditor is not null)
            await ImportEditor(vm);
        else if (_dialogs() is { } dialogs)
            await dialogs.ShowDialogAsync(new V2ImportWindow { DataContext = vm });
        if (vm.Result is null)
            return;
        await LoadAsync(Period?.Id);
        if (vm.ImportedPeriod is { } k && _periods.FirstOrDefault(p => p.Year == k.Year && p.Month == k.Month) is { } imported && imported.Id != Period?.Id)
            await LoadAsync(imported.Id);
    }

    /// <summary>A9: bitta qator — davomatdagi kelgan kunlar Kun ustuniga.</summary>
    [RelayCommand]
    public Task CopyAttendanceAsync(PayrollLineRow? row) =>
        row is { CanCopyAttendance: true } ? CopyAsync([row.EmployeeId]) : Task.CompletedTask;

    private bool CanCopyAll() => CanEditOpen && _ordered.Any(r => r.CanCopyAttendance);

    [RelayCommand(CanExecute = nameof(CanCopyAll))]
    public async Task CopyAllAttendanceAsync()
    {
        var rows = _ordered.Where(r => r.CanCopyAttendance).ToList();
        if (rows.Count == 0 || Key is not { } key || _dialogs() is not { } dialogs)
            return;
        if (!await dialogs.ConfirmAsync(Strings.ConfirmCopyAll(rows.Count, Strings.Month(key))))
            return;
        await CopyAsync(null);
    }

    private async Task CopyAsync(IReadOnlyList<Guid>? ids)
    {
        if (!CanEditOpen || Period is not { } period)
            return;
        await WhenSavedAsync();
        CopyAttendanceResponse? res = null;
        if (!await RunAsync(async () => res = await _api.PostAsync<CopyAttendanceResponse>(ApiV2.Routes.CopyAttendance(period.Id), new CopyAttendanceRequest(ids))))
            return;
        foreach (var line in res!.Lines)
            RowOf(line.EmployeeId)?.Accept(line);
        RefreshSummary();
    }

    /// <summary>5.3: Avanslar oynasi (katakka bosish yoki F2).</summary>
    [RelayCommand]
    public async Task OpenAdvancesAsync(PayrollLineRow? row)
    {
        if (row is null || Period is not { } period || _dialogs() is not { } dialogs)
            return;
        SelectedRow = row;
        var vm = new V2AdvancesViewModel(_api, period, row, CanEditOpen, ShortInputEnabled, _today(), () => LoadAsync(period.Id), dialogs);
        await vm.LoadAsync();
        await dialogs.ShowDialogAsync(new V2AdvancesWindow { DataContext = vm });
    }

    /// <summary>Server amali: xato — ekranda (o'z tilida); true — muvaffaqiyat.</summary>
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
            return false; // qobiq qatlami
        }
        catch (ApiException ex)
        {
            Error = ex.Code == ProblemCodes.PeriodOpenExists && _periods.FirstOrDefault(p => p.Status == PeriodStatus.Open) is { } open
                ? Strings.OpenPeriodFirst(new MonthKey(open.Year, open.Month))
                : V2Errors.Text(ex, Key);
            return false;
        }
    }

    [RelayCommand]
    private void DismissError() => Error = null;

    /// <summary>Til almashdi — hisoblangan matnlar.</summary>
    public void RefreshTexts()
    {
        BranchOptions[0] = new BranchOption(null, Strings.BranchAll);
        if (Branch?.Id is null)
            Branch = BranchOptions[0];
        OnPropertyChanged(nameof(MonthLabel));
        OnPropertyChanged(nameof(ClosedAtText));
        OnPropertyChanged(nameof(PeriodActionText));
        foreach (var row in _ordered)
            row.RefreshAll();
        RefreshSummary();
    }
}

/// <summary>Server xatosi — UI tilida (kod / Core DomainError nomi bo'yicha; noma'lum — server matni).</summary>
public static class V2Errors
{
    public static string Text(ApiException ex, MonthKey? month = null) => ex.Code switch
    {
        ProblemCodes.PeriodClosed => Strings.Domain(new DomainException(DomainError.PeriodClosed, ex.Message, Args(month))),
        ProblemCodes.LineNotEmpty => Strings.LineNotEmpty,
        ProblemCodes.NoPermission => Strings.NoPermission,
        ProblemCodes.IdConflict => Strings.IdConflict,
        ProblemCodes.Maintenance => Strings.ServerMaintenance,
        ProblemCodes.AccountLocked => Locked(ex),
        _ when Enum.TryParse<DomainError>(ex.Detail, out var error) && Enum.IsDefined(error) => Strings.Domain(new DomainException(error, ex.Message, Args(month))),
        _ => ex.Message,
    };

    private static object[] Args(MonthKey? month) => month is { } m ? [m] : [];

    /// <summary>B4 (1i): 429 ACCOUNT_LOCKED — Detail: necha daqiqa qoldi (server); o'qib bo'lmasa — server matni.</summary>
    private static string Locked(ApiException ex) =>
        int.TryParse(ex.Detail, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) && minutes > 0
            ? Strings.AccountLocked(minutes)
            : ex.Message;
}

/// <summary>«Xodim qo'shish» menyusi elementi (flyout vizual daraxtdan tashqarida — buyruq elementning o'zida).</summary>
public sealed record MissingEmployeeOption(Guid Id, string Name, System.Windows.Input.ICommand Add);
