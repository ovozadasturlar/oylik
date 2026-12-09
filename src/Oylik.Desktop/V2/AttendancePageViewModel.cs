using System.Collections.ObjectModel;
using System.Globalization;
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
using AttendanceType = Oylik.Contracts.AttendanceType;
using CalcMode = Oylik.Contracts.V2.CalcMode;
using UserRole = Oylik.Contracts.V2.UserRole;

namespace Oylik.Desktop.V2;

/// <summary>Oy jadvali katagi (server <see cref="AttendanceDayDto"/>): rang — <see cref="DayStatus"/>, «kech», qo'lda/bekor belgilari.</summary>
public sealed partial class AttendanceCellV2 : ObservableObject
{
    public AttendanceCellV2(AttendanceRowV2 row, AttendanceDayDto day, int hoursPerDay)
    {
        Row = row;
        Day = day;
        var blank = day.Date.DayOfWeek == DayOfWeek.Sunday ? AttendanceBrushes.SundayBg : AttendanceBrushes.Empty;
        var hours = day.WorkedMinutes > 0 ? CellHours(day.WorkedMinutes) : "";
        var late = day.LateMinutes is > 0;
        (Background, Text, Foreground, Weight, var tip) = day.Status switch
        {
            DayStatus.Full => (AttendanceBrushes.Full, hours, Ink(late), FontWeight.Normal, Strings.HoursTip(day.WorkedMinutes / 60m)),
            DayStatus.Partial => (AttendanceBrushes.Partial, hours, Ink(late), FontWeight.Normal, Strings.HoursTip(day.WorkedMinutes / 60m)),
            DayStatus.Missing => (AttendanceBrushes.Short, hours, Ink(late), FontWeight.Normal,
                day.WorkedMinutes > 0 ? Strings.HoursTip(day.WorkedMinutes / 60m) : Strings.StatusAbsent),
            DayStatus.OpenNoOut => (AttendanceBrushes.Open, hours.Length > 0 ? hours : "?", AttendanceBrushes.OpenText, FontWeight.Bold, Strings.CellNeedsConfirm),
            DayStatus.Inside => (AttendanceBrushes.Inside, hours + "•", late ? AttendanceBrushes.OpenText : AttendanceBrushes.InsideText, FontWeight.Bold, Strings.CellInside),
            DayStatus.Late => (AttendanceBrushes.Partial, "", AttendanceBrushes.Ink, FontWeight.Normal, Strings.StatusLate(day.LateMinutes ?? 0)),
            DayStatus.NotStarted => (AttendanceBrushes.HeaderBg, "", AttendanceBrushes.Muted, FontWeight.Normal, Strings.StatusNotStarted),
            DayStatus.Excused => (AttendanceBrushes.NavActive, Strings.ExcusedMark(day.ExcusedPaid == false ? ExcusedKind.Unpaid : ExcusedKind.Paid),
                AttendanceBrushes.NavActiveText, FontWeight.Bold, Strings.ExcusedTip(day.ExcusedPaid != false)),
            DayStatus.Off => (blank, "", AttendanceBrushes.Ink, FontWeight.Normal, Strings.PlanOff),
            _ => (blank, "", AttendanceBrushes.Ink, FontWeight.Normal, (string?)null),
        };
        var lines = new List<string>();
        if (day.Planned is { } planned)
            lines.Add(Strings.PlanRange(planned));
        if (tip is not null)
            lines.Add(tip);
        if (late && day.Status != DayStatus.Late)
            lines.Add(Strings.StatusLateMark(day.LateMinutes!.Value));
        if (day.HasManual)
            lines.Add(Strings.CellHasManual);
        if (day.HasVoided)
            lines.Add(Strings.CellHasVoided);
        Tip = lines.Count == 0 ? null : string.Join("\n", lines);
        _ = hoursPerDay;
    }

    private static IBrush Ink(bool late) => late ? AttendanceBrushes.OpenText : AttendanceBrushes.Ink;

    /// <summary>Katakka sig'ishi uchun 1 xona (9,72 → 9,7); aniq qiymat tooltip'da va kun tafsilotida.</summary>
    private static string CellHours(int minutes) => NumberText.Days(Math.Round(minutes / 60m, 1, MidpointRounding.AwayFromZero));

    public AttendanceRowV2 Row { get; }
    public AttendanceDayDto Day { get; }
    public DateOnly Date => Day.Date;
    public string Text { get; }
    public IBrush Background { get; }
    public IBrush Foreground { get; }
    public FontWeight Weight { get; }
    public string? Tip { get; }
    public bool HasManual => Day.HasManual;
    public bool HasVoided => Day.HasVoided;
    public bool IsSchedule => Row.IsSchedule;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BorderBrush))]
    private bool _isSelected;

    public IBrush BorderBrush => IsSelected ? AttendanceBrushes.Selected : AttendanceBrushes.CellBorder;
}

/// <summary>Oy jadvali qatori — obyekt turtkida qayta ishlatiladi (aylantirish joyi saqlanadi), kataklari almashadi.</summary>
public sealed partial class AttendanceRowV2(Guid employeeId) : ObservableObject
{
    public Guid EmployeeId { get; } = employeeId;

    [ObservableProperty] private AttendanceEmployeeDto? _dto;
    [ObservableProperty] private IReadOnlyList<AttendanceCellV2> _cells = [];
    [ObservableProperty] private IBrush _nameBackground = AttendanceBrushes.Empty;
    [ObservableProperty] private string _nameTip = "";

    public string Name => Dto?.FullName ?? "";
    public bool IsSchedule => Dto?.CalcMode == CalcMode.Schedule;
    public Guid? BranchId => Dto?.BranchId;
    public string DaysText => Dto is { AttendedDays: > 0 } d ? d.AttendedDays.ToString(CultureInfo.InvariantCulture) : "";
    public string HoursText => Dto is { TotalMinutes: > 0 } d ? NumberText.Days(Math.Round(d.TotalMinutes / 60m, 2)) : "";

    internal void Update(AttendanceEmployeeDto dto, int hoursPerDay, DateOnly? today)
    {
        Dto = dto;
        Cells = [.. dto.Days.Select(d => new AttendanceCellV2(this, d, hoursPerDay))];
        // H12: bugun kechikmoqda (sariq) / kelmadi (qizil) — ism katagi
        var now = today is { } t ? dto.Days.FirstOrDefault(d => d.Date == t) : null;
        (NameBackground, var mark) = now?.Status switch
        {
            DayStatus.Late => (AttendanceBrushes.NameLate, Strings.StatusLate(now.LateMinutes ?? 0)),
            DayStatus.Missing when IsSchedule && now.WorkedMinutes == 0 => (AttendanceBrushes.NameAbsent, Strings.StatusAbsent),
            _ => (AttendanceBrushes.Empty, (string?)null),
        };
        NameTip = mark is null ? dto.FullName : $"{dto.FullName}\n{mark}";
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(IsSchedule));
        OnPropertyChanged(nameof(DaysText));
        OnPropertyChanged(nameof(HoursText));
    }
}

/// <summary>Kun tafsilotidagi voqea: vaqt · tur · manba (eshik/telefon/qo'lda) · izoh/bekor sababi.</summary>
public sealed class DayEventV2(EventV2Dto e, DateOnly day, TimeZoneInfo zone, bool canEdit, Func<EventV2Dto, Task> voidAction)
{
    private DateTimeOffset Local => TimeZoneInfo.ConvertTime(e.OccurredAt, zone);
    public EventV2Dto Event => e;
    public string Time => DateOnly.FromDateTime(Local.DateTime) == day ? Local.ToString("HH:mm") : Local.ToString("dd.MM HH:mm");
    public string TypeText => e.Type == AttendanceType.In ? Strings.EventIn : Strings.EventOut;
    public IBrush TypeBrush => e.Type == AttendanceType.In ? AttendanceBrushes.InsideText : AttendanceBrushes.OpenText;
    public string Source => e.IsManual ? Strings.ManualSource : e.Source;
    public string? Note => e.IsVoided ? Strings.VoidedBecause(e.VoidReason) : e.Note;
    public bool HasNote => !string.IsNullOrEmpty(Note);
    public bool IsVoided => e.IsVoided;
    public bool CanVoid => !e.IsVoided && canEdit;
    public bool HasClockSkew => e.ClockSkew;
    public TextDecorationCollection? Decorations => e.IsVoided ? TextDecorations.Strikethrough : null;
    public double Opacity => e.IsVoided ? 0.55 : 1;
    public IAsyncRelayCommand VoidCommand { get; } = new AsyncRelayCommand(() => voidAction(e));
}

/// <summary>«Tasdiqlash kerak» (A2–A3): ochiq Keldi — Ketdi vaqti; yetim Ketdi — Keldi vaqti (taklif: server yoki 18:00/08:00).</summary>
public sealed partial class PendingItemV2 : ObservableObject
{
    private readonly AttendancePageViewModel _parent;
    private readonly TimeZoneInfo _zone;

    public PendingItemV2(AttendancePageViewModel parent, PendingEventDto pending, TimeZoneInfo zone)
    {
        _parent = parent;
        Pending = pending;
        _zone = zone;
        _time = pending.SuggestedAt is { } s ? TimeZoneInfo.ConvertTime(s, zone).ToString("HH:mm") : ""; // 0.3.5: taklif yo'q — bo'sh
    }

    public PendingEventDto Pending { get; }

    /// <summary>B4 (3a): tasdiqlash so'rovining Id'si — qayta bosishda o'sha (ro'yxat yangilanguncha).</summary>
    public Guid RequestId { get; } = Guid.NewGuid();

    private DateTimeOffset Local => TimeZoneInfo.ConvertTime(Pending.Event.OccurredAt, _zone);
    public bool IsOpenIn => Pending.Kind == PendingKind.OpenNoOut;
    public string Name => Pending.FullName;
    public string When => $"{Local:dd.MM} {(IsOpenIn ? Strings.EventIn : Strings.EventOut)} {Local:HH:mm}";
    public string Problem => IsOpenIn ? Strings.IssueOpenNoOut : Strings.IssueOrphanOut;
    public string InputLabel => IsOpenIn ? Strings.EventOut : Strings.EventIn;
    public string SaveText => IsOpenIn ? Strings.Save : Strings.AddIn;
    public DateOnly Date => DateOnly.FromDateTime(Local.DateTime);

    /// <summary>0.3.5: server oralig'i bor — kiritish va saqlash shu oraliqda; yo'q — faqat ortiqcha voqeani bekor qilish.</summary>
    public bool HasWindow => Pending is { WindowStart: not null, WindowEnd: not null };

    /// <summary>Oraliq «11:16 – 14:37»; chegara voqea kunidan boshqa kunda bo'lsa sana bilan («16.11 23:51 – 17.11 05:59»).</summary>
    public string WindowRange
    {
        get
        {
            if (!HasWindow)
                return "";
            var (start, end) = (TimeZoneInfo.ConvertTime(Pending.WindowStart!.Value, _zone), TimeZoneInfo.ConvertTime(Pending.WindowEnd!.Value, _zone));
            return start.Date == Local.Date && end.Date == Local.Date ? $"{start:HH:mm} – {end:HH:mm}" : $"{start:dd.MM HH:mm} – {end:dd.MM HH:mm}";
        }
    }

    public string WindowText => HasWindow ? Strings.PendingWindow(WindowRange) : Strings.PendingNoWindow;

    [ObservableProperty] private string _time;

    [RelayCommand(CanExecute = nameof(HasWindow))]
    private Task Save() => _parent.ResolvePendingAsync(this);

    [RelayCommand]
    private Task Void() => _parent.VoidEventAsync(Pending.Event, Pending.FullName);

    [RelayCommand]
    private Task Show() => _parent.ShowPendingAsync(this);

    /// <summary>
    /// 0.3.5: kiritilgan HH:mm — oraliqqa tushadigan sana bilan (yarim tun o'tishi ham): Ketdi — oraliqdagi birinchi shu vaqt, Keldi — oxirgisi.
    /// Format xato, oraliq yo'q yoki oraliqdan tashqari — null (saqlanmaydi).
    /// </summary>
    public DateTimeOffset? ResolveTime()
    {
        if (!HasWindow || !TimeInput.TryParseTime(Time, out var t))
            return null;
        var (start, end) = (Pending.WindowStart!.Value, Pending.WindowEnd!.Value);
        var matches = new List<DateTimeOffset>();
        for (var day = TimeZoneInfo.ConvertTime(start, _zone).Date; day <= TimeZoneInfo.ConvertTime(end, _zone).Date; day = day.AddDays(1))
        {
            var local = day + t.ToTimeSpan();
            var candidate = new DateTimeOffset(local, _zone.GetUtcOffset(local));
            if (candidate >= start && candidate <= end)
                matches.Add(candidate);
        }
        return matches.Count == 0 ? null : IsOpenIn ? matches[0] : matches[^1];
    }

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(When));
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(InputLabel));
        OnPropertyChanged(nameof(SaveText));
        OnPropertyChanged(nameof(WindowText));
    }
}

/// <summary>
/// B2.3: Davomat ekrani (TZ 8) — serverdan: oy jadvali (DayStatus ranglari, kech/qo'lda/bekor belgilari, kelgan kun · Σ soat),
/// kun tafsiloti (voqealar manbasi bilan, juftliklar; Voqea qo'shish, Bekor qilish — sabab majburiy), «Tasdiqlash kerak»,
/// «Bugun» paneli, jadvalli xodim katak menyusi (Dam / Boshqa vaqt / Sababli — izoh majburiy). Turtkida joyida yangilanadi;
/// Rahbar — faqat ko'rish (tasdiqlash ro'yxati server tomonidan unga yopiq).
/// </summary>
public sealed partial class AttendancePageViewModel : ObservableObject, IDisposable
{
    private readonly IOylikApi _api;
    private readonly Func<IDialogs?> _dialogs;
    private readonly TimeZoneInfo _zone;
    private readonly Dictionary<Guid, AttendanceRowV2> _rows = [];
    private List<AttendanceRowV2> _ordered = [];
    private (Guid EmployeeId, DateOnly Date)? _selectedKey;
    private AttendanceCellV2? _selected;
    private int _hoursPerDay = 8;
    private int _greenPercent = 95, _yellowPercent = 75;

    /// <summary>H12 kun yakuni ranglari (server sozlamasidan).</summary>
    public string LegendDoneGreen => Strings.LegendDoneAtLeast(_greenPercent);
    public string LegendDoneYellow => Strings.LegendDoneAtLeast(_yellowPercent);
    public string LegendDoneRed => Strings.LegendDoneBelow(_yellowPercent);
    private int _version;
    private int _detailVersion;

    public AttendancePageViewModel(IOylikApi api, UserRole role, Func<IDialogs?> dialogs, Func<DateOnly>? today = null, TimeZoneInfo? zone = null)
    {
        _api = api;
        Role = role;
        _dialogs = dialogs;
        _zone = zone ?? TimeZoneInfo.Local;
        var start = (today ?? (() => DateOnly.FromDateTime(DateTime.Now)))();
        _month = new MonthKey(start.Year, start.Month);
        TodayPanel = new TodayPanelViewModel(api, _zone) { Filter = id => MatchesBranch(_rows.GetValueOrDefault(id)?.BranchId) };
        BranchFilters.Add(new BranchOption(null, Strings.BranchAll));
        _branchFilter = BranchFilters[0];
    }

    public UserRole Role { get; }
    public bool CanEdit => Role is UserRole.Admin or UserRole.Buxgalter;
    public TodayPanelViewModel TodayPanel { get; }

    /// <summary>
    /// Kun sarlavhalari — butunicha almashtiriladi (bittalab Add emas): gorizontal StackPanel ichidagi ItemsControl
    /// elementlar qo'shilganda o'z kengligini qayta o'lchamay 0 da qolardi (sarlavha qatori bo'sh chiqardi).
    /// </summary>
    [ObservableProperty] private IReadOnlyList<AttendanceDayHeader> _dayHeaders = [];
    public ObservableCollection<AttendanceRowV2> Rows { get; } = [];
    public ObservableCollection<PendingItemV2> Pending { get; } = [];
    public ObservableCollection<DayEventV2> DayEvents { get; } = [];
    public ObservableCollection<BranchOption> BranchFilters { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonthLabel))]
    private MonthKey _month;

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private BranchOption? _branchFilter;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _hasEvents = true;
    [ObservableProperty] private bool _hasScheduleRows;
    [ObservableProperty] private string _pendingTitle = "";

    [ObservableProperty] private string _dayTitle = Strings.DayDetailHint;
    [ObservableProperty] private string? _dayPlan;
    [ObservableProperty] private string? _dayPairs;
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _isAdding;
    [ObservableProperty] private bool _addIsIn = true;
    [ObservableProperty] private DateTime? _addDate;
    [ObservableProperty] private string _addTime = "";
    [ObservableProperty] private string _addNote = "";
    [ObservableProperty] private string? _addError;

    public string MonthLabel => Strings.MonthLabel(Month);
    public bool HasPending => Pending.Count > 0;
    public bool HasNoDayEvents => HasSelection && DayEvents.Count == 0;
    public bool HasBranches => BranchFilters.Count > 2;
    public bool CanAdd => HasSelection && CanEdit;
    public AttendanceCellV2? Selected => _selected;
    public AttendanceRowV2? RowOf(Guid employeeId) => _rows.GetValueOrDefault(employeeId);

    // ---------- Yuklash ----------

    /// <summary>Oy hali tanlanmagan — birinchi yuklashda server «bugun»i bo'yicha (o'rnatma zonasi/soati, mashinaniki emas).</summary>
    private bool _monthFromServer = true;

    public async Task LoadAsync()
    {
        var version = ++_version;
        if (_monthFromServer)
        {
            await TodayPanel.LoadAsync();
            if (TodayPanel.Today is { } t)
            {
                _monthFromServer = false;
                Month = new MonthKey(t.Year, t.Month);
            }
        }
        try
        {
            var month = _api.GetAsync<AttendanceMonthDto>($"{ApiV2.Routes.Attendance}?year={Month.Year}&month={Month.Month}");
            var branches = _api.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches);
            var settings = _api.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
            var pending = CanEdit ? _api.GetAsync<List<PendingEventDto>>(ApiV2.Routes.AttendancePending) : null;
            var today = TodayPanel.LoadAsync();
            await Task.WhenAll(new Task?[] { month, branches, settings, pending, today }.OfType<Task>());
            if (version != _version)
                return;
            _hoursPerDay = settings.Result.HoursPerDay;
            (_greenPercent, _yellowPercent) = (settings.Result.Policy.GreenPercent ?? 95, settings.Result.Policy.YellowPercent ?? 75);
            OnPropertyChanged(nameof(LegendDoneGreen));
            OnPropertyChanged(nameof(LegendDoneYellow));
            OnPropertyChanged(nameof(LegendDoneRed));
            RebuildBranches(branches.Result);
            Apply(month.Result);
            if (pending is not null)
                ApplyPending(pending.Result);
            TodayPanel.Build();
            Error = null;
        }
        catch (ServerUnavailableException)
        {
            return;
        }
        catch (ApiException ex)
        {
            if (version == _version)
                Error = V2Errors.Text(ex);
            return;
        }
        await RefreshDetailAsync();
    }

    /// <summary>Turtki: voqealar / xodimlar / jadvallar / sozlamalar — joyida (tanlangan katak, aylantirish, qo'shish formasi saqlanadi).</summary>
    public Task OnNudge(SyncNudge nudge) =>
        nudge.Topic is SyncTopic.Events or SyncTopic.Employees or SyncTopic.Schedules or SyncTopic.Settings or SyncTopic.All
            ? LoadAsync()
            : Task.CompletedTask;

    private void RebuildBranches(IReadOnlyList<BranchDto> branches)
    {
        var wanted = branches.OrderBy(b => b.SortOrder).ThenBy(b => b.Name, NameComparer.Instance).Select(b => new BranchOption(b.Id, b.Name)).ToList();
        if (BranchFilters.Skip(1).Take(wanted.Count).SequenceEqual(wanted) && BranchFilters.Count == wanted.Count + 2)
            return;
        var selected = BranchFilter?.Id;
        while (BranchFilters.Count > 1)
            BranchFilters.RemoveAt(1);
        foreach (var b in wanted)
            BranchFilters.Add(b);
        BranchFilters.Add(new BranchOption(Guid.Empty, Strings.BranchUnassigned));
        BranchFilter = BranchFilters.FirstOrDefault(b => b.Id == selected) ?? BranchFilters[0];
        OnPropertyChanged(nameof(HasBranches));
    }

    private void Apply(AttendanceMonthDto month)
    {
        var today = TodayPanel.Today;
        if (DayHeaders.Count != month.To.Day || DayHeaders.Count == 0 || _headersFor != (Month, today))
        {
            _headersFor = (Month, today);
            var headers = new List<AttendanceDayHeader>(31);
            for (var d = month.From; d <= month.To; d = d.AddDays(1))
                headers.Add(new AttendanceDayHeader(d, d == today));
            DayHeaders = headers;
        }
        var ordered = new List<AttendanceRowV2>(month.Employees.Count);
        foreach (var e in month.Employees)
        {
            if (!_rows.TryGetValue(e.EmployeeId, out var row))
                _rows[e.EmployeeId] = row = new AttendanceRowV2(e.EmployeeId);
            row.Update(e, _hoursPerDay, today);
            ordered.Add(row);
        }
        foreach (var gone in _rows.Keys.Except(month.Employees.Select(e => e.EmployeeId)).ToList())
            _rows.Remove(gone);
        _ordered = ordered;
        HasEvents = month.Employees.Any(e => e.Days.Any(d => d.WorkedMinutes > 0 || d.Status is DayStatus.OpenNoOut or DayStatus.Inside));
        HasScheduleRows = ordered.Any(r => r.IsSchedule);
        BuildRows();
        Reselect();
    }

    private (MonthKey, DateOnly?)? _headersFor;

    private bool MatchesBranch(Guid? branchId) => BranchFilter?.Id is not { } b || (branchId ?? Guid.Empty) == b;

    private void BuildRows()
    {
        var search = SearchText.Trim();
        var visible = _ordered.Where(r => MatchesBranch(r.BranchId))
            .Where(r => search.Length == 0 || r.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToList();
        if (!Rows.SequenceEqual(visible))
        {
            Rows.Clear();
            foreach (var r in visible)
                Rows.Add(r);
        }
    }

    partial void OnSearchTextChanged(string value) => BuildRows();

    partial void OnBranchFilterChanged(BranchOption? value)
    {
        BuildRows();
        TodayPanel.Build();
        ApplyPending(_pendingAll);
    }

    private List<PendingEventDto> _pendingAll = [];

    private void ApplyPending(List<PendingEventDto> pending)
    {
        _pendingAll = pending;
        var typed = Pending.ToDictionary(p => p.Pending.Event.Id, p => p.Time);
        Pending.Clear();
        foreach (var p in pending.Where(p => MatchesBranch(_rows.GetValueOrDefault(p.EmployeeId)?.BranchId)))
        {
            var item = new PendingItemV2(this, p, _zone);
            if (typed.TryGetValue(p.Event.Id, out var time))
                item.Time = time; // turtki kiritilayotgan vaqtni yo'qotmaydi
            Pending.Add(item);
        }
        PendingTitle = Strings.IssuesTitle(Pending.Count);
        OnPropertyChanged(nameof(HasPending));
    }

    [RelayCommand]
    private async Task PrevMonth()
    {
        _monthFromServer = false;
        Month = Month.Previous();
        ClearSelection();
        await LoadAsync();
    }

    [RelayCommand]
    private async Task NextMonth()
    {
        _monthFromServer = false;
        Month = Month.Next();
        ClearSelection();
        await LoadAsync();
    }

    // ---------- Kun tafsiloti ----------

    public void SelectCell(AttendanceCellV2 cell)
    {
        if (_selected is not null)
            _selected.IsSelected = false;
        _selected = cell;
        _selectedKey = (cell.Row.EmployeeId, cell.Date);
        cell.IsSelected = true;
        IsAdding = false;
        OnPropertyChanged(nameof(Selected));
        _ = RefreshDetailAsync();
    }

    public Task SelectAsync(Guid employeeId, DateOnly date)
    {
        if (RowOf(employeeId)?.Cells.FirstOrDefault(c => c.Date == date) is { } cell)
        {
            SelectCell(cell);
            return WhenDetailAsync;
        }
        return Task.CompletedTask;
    }

    /// <summary>Qayta qurilgan kataklardan tanlanganini kalit bo'yicha qayta topadi.</summary>
    private void Reselect()
    {
        _selected = _selectedKey is { } k ? RowOf(k.EmployeeId)?.Cells.FirstOrDefault(c => c.Date == k.Date) : null;
        if (_selected is not null)
            _selected.IsSelected = true;
        else
            _selectedKey = null;
        OnPropertyChanged(nameof(Selected));
    }

    private void ClearSelection()
    {
        _selected = null;
        _selectedKey = null;
        IsAdding = false;
        OnPropertyChanged(nameof(Selected));
        _ = RefreshDetailAsync();
    }

    public Task WhenDetailAsync { get; private set; } = Task.CompletedTask;

    private Task RefreshDetailAsync() => WhenDetailAsync = LoadDetailAsync();

    private async Task LoadDetailAsync()
    {
        var version = ++_detailVersion;
        if (_selected is not { } cell)
        {
            DayEvents.Clear();
            HasSelection = false;
            DayTitle = Strings.DayDetailHint;
            DayPlan = null;
            DayPairs = null;
            OnPropertyChanged(nameof(HasNoDayEvents));
            OnPropertyChanged(nameof(CanAdd));
            return;
        }
        HasSelection = true;
        OnPropertyChanged(nameof(CanAdd));
        DayTitle = Strings.DayTitle(cell.Row.Name, cell.Date, cell.Day.WorkedMinutes / 60m);
        DayPlan = cell.IsSchedule ? cell.Tip : null;
        try
        {
            var detail = await _api.GetAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={cell.Row.EmployeeId}&date={cell.Date:yyyy-MM-dd}");
            if (version != _detailVersion)
                return;
            DayEvents.Clear();
            foreach (var e in detail.Events)
                DayEvents.Add(new DayEventV2(e, cell.Date, _zone, CanEdit, ev => VoidEventAsync(ev, cell.Row.Name)));
            DayTitle = Strings.DayTitle(cell.Row.Name, cell.Date, detail.WorkedMinutes / 60m);
            DayPairs = detail.Pairs.Count == 0 ? null : string.Join("  ·  ", detail.Pairs.Select(PairText));
        }
        catch (ServerUnavailableException)
        {
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
        OnPropertyChanged(nameof(HasNoDayEvents));
    }

    private string PairText(PairDto p)
    {
        var start = TimeZoneInfo.ConvertTime(p.In, _zone).ToString("HH:mm");
        var end = p.Out is { } o ? TimeZoneInfo.ConvertTime(o, _zone).ToString("HH:mm") : "…";
        return $"{start}–{end} ({Strings.HoursMinutes(p.Minutes)})";
    }

    [RelayCommand]
    private void StartAdd()
    {
        if (_selected is null || !CanEdit)
            return;
        AddDate = _selected.Date.ToDateTime(TimeOnly.MinValue);
        var hasIn = DayEvents.Any(e => !e.IsVoided && e.Event.Type == AttendanceType.In);
        AddIsIn = !hasIn;
        AddTime = hasIn ? "18:00" : "08:00";
        AddNote = "";
        AddError = null;
        _addRequestId = Guid.NewGuid();
        IsAdding = true;
    }

    /// <summary>B4 (3a): qo'lda voqea so'rovining Id'si — forma ochilganda; qayta urinishda o'sha.</summary>
    private Guid _addRequestId = Guid.NewGuid();

    [RelayCommand]
    private void CancelAdd() => IsAdding = false;

    [RelayCommand]
    public async Task SaveAddAsync()
    {
        if (_selected is null || AddDate is not { } date || !CanEdit)
            return;
        if (!TimeInput.TryParseTime(AddTime, out var t))
        {
            AddError = Strings.InvalidTime;
            return;
        }
        var local = date.Date + t.ToTimeSpan();
        var at = new DateTimeOffset(local, _zone.GetUtcOffset(local));
        var request = new CreateManualEventRequest(_selected.Row.EmployeeId, AddIsIn ? AttendanceType.In : AttendanceType.Out, at,
            string.IsNullOrWhiteSpace(AddNote) ? null : AddNote.Trim(), _addRequestId);
        try
        {
            await _api.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents, request);
        }
        catch (ServerUnavailableException)
        {
            return;
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.IdConflict)
        {
            _addRequestId = Guid.NewGuid(); // avvalgi urinish boshqa qiymat bilan saqlangan — jadvalda ko'rinadi; qayta saqlash — yangi voqea
            await LoadAsync();
            AddError = V2Errors.Text(ex);
            return;
        }
        catch (ApiException ex)
        {
            AddError = V2Errors.Text(ex);
            return;
        }
        AddError = null;
        IsAdding = false;
        await LoadAsync();
    }

    // ---------- Tasdiqlash va bekor qilish (A2–A3, A11) ----------

    public async Task ShowPendingAsync(PendingItemV2 item)
    {
        var month = new MonthKey(item.Date.Year, item.Date.Month);
        if (month != Month)
        {
            _monthFromServer = false;
            Month = month;
            await LoadAsync();
        }
        await SelectAsync(item.Pending.EmployeeId, item.Date);
    }

    public async Task ResolvePendingAsync(PendingItemV2 item)
    {
        if (!CanEdit)
            return;
        // 0.3.5: faqat server oralig'idagi vaqt — juftlik albatta hosil bo'ladi (taklif aylanib qolmaydi)
        if (!item.HasWindow)
        {
            Error = Strings.PendingNoWindow;
            return;
        }
        if (!TimeInput.TryParseTime(item.Time, out _))
        {
            Error = Strings.InvalidTime;
            return;
        }
        if (item.ResolveTime() is not { } at)
        {
            Error = Strings.PendingOutsideWindow(item.WindowRange);
            return;
        }
        var type = item.IsOpenIn ? AttendanceType.Out : AttendanceType.In;
        string? conflict = null;
        try
        {
            await _api.PostAsync<EventV2Dto>(ApiV2.Routes.AttendanceEvents,
                new CreateManualEventRequest(item.Pending.EmployeeId, type, at, Strings.ConfirmedNote, item.RequestId, item.Pending.Event.Id));
        }
        catch (ServerUnavailableException)
        {
            return; // qayta bosish — o'sha Id
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.IdConflict)
        {
            conflict = V2Errors.Text(ex); // avvalgi urinish boshqa vaqt bilan saqlangan — ro'yxat yangilanadi
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.AlreadyResolved)
        {
            // boshqa joyda hal qilingan — xato emas, ro'yxat yangilanadi
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.OutsideWindow)
        {
            Error = ex.Message; // ma'lumot o'zgargan (yangi voqea oraliqni toraytirdi) — server matni oraliq bilan
            return;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
            return;
        }
        await LoadAsync();
        if (conflict is not null)
            Error = conflict;
    }

    public async Task VoidEventAsync(EventV2Dto e, string name)
    {
        if (!CanEdit || _dialogs() is not { } dialogs)
            return;
        var local = TimeZoneInfo.ConvertTime(e.OccurredAt, _zone);
        var what = $"{name} — {(e.Type == AttendanceType.In ? Strings.EventIn : Strings.EventOut)} {local:dd.MM HH:mm}";
        var reason = await dialogs.PromptAsync(Strings.VoidTitle, Strings.VoidPrompt(what), Strings.VoidReasonWatermark);
        if (string.IsNullOrWhiteSpace(reason))
            return;
        if (await RunAsync(() => _api.PostAsync<EventV2Dto>(ApiV2.Routes.VoidEvent(e.Id), new VoidEventRequest(reason.Trim()))))
            await LoadAsync();
    }

    // ---------- 5.10: jadvalli xodim katak menyusi — Dam / Boshqa vaqt (H2), Sababli (H8); izoh majburiy ----------

    private async Task<string?> AskNoteAsync(string title, AttendanceCellV2 cell) =>
        _dialogs() is { } dialogs
            ? (await dialogs.PromptAsync(title, Strings.NoteRequiredPrompt(Strings.DayLine(cell.Row.Name, cell.Date)), Strings.NoteWatermark))?.Trim() is { Length: > 0 } note ? note : null
            : null;

    private static string Plain(string menu) => menu.TrimEnd('…');

    private async Task DayChangeAsync(Func<Task> action)
    {
        if (await RunAsync(action))
            await LoadAsync();
    }

    public async Task SetDayOffAsync(AttendanceCellV2 cell)
    {
        if (!CanEdit || await AskNoteAsync(Plain(Strings.MenuDayOff), cell) is not { } note)
            return;
        await DayChangeAsync(() => V2EmployeeDays.SetOffAsync(_api, cell.Row.EmployeeId, cell.Date, note));
    }

    public async Task SetOtherTimeAsync(AttendanceCellV2 cell)
    {
        if (!CanEdit || _dialogs() is not { } dialogs)
            return;
        var (start, minutes) = ParsePlanned(cell.Day.Planned);
        var values = await dialogs.PromptFieldsAsync(Strings.OtherTimeTitle, Strings.NoteRequiredPrompt(Strings.DayLine(cell.Row.Name, cell.Date)),
            (Strings.FieldStart, start, "08:00"), (Strings.FieldDuration, Strings.HoursMinutes(minutes), "9:00"),
            (Strings.FieldBreak, "", Strings.BreakFromScheduleWatermark), (Strings.Note, "", Strings.NoteWatermark));
        if (values is null)
            return;
        if (!TimeInput.TryParseTime(values[0], out var t))
        {
            Error = Strings.InvalidTime;
            return;
        }
        if (!TimeInput.TryParseDuration(values[1], out var duration))
        {
            Error = Strings.InvalidDuration;
            return;
        }
        // B4 (2b): tanaffus (daqiqa) — bo'sh: jadvaldagidek (server shablondan), 0: tanaffussiz
        int? breakMinutes = null;
        if (values[2].Trim() is { Length: > 0 } breakText)
        {
            if (!int.TryParse(breakText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var b) || b >= duration)
            {
                Error = Strings.InvalidBreak;
                return;
            }
            breakMinutes = b;
        }
        if (string.IsNullOrWhiteSpace(values[3]))
        {
            Error = Strings.NoteRequired;
            return;
        }
        await DayChangeAsync(() => V2EmployeeDays.SetShiftAsync(_api, cell.Row.EmployeeId, cell.Date, t, duration, breakMinutes, values[3].Trim()));
    }

    /// <summary>«08:00–20:00» → boshlanish va davomiylik (tungi smena — ertasi kun); yo'q bo'lsa 08:00 · 9 soat.</summary>
    public static (string Start, int Minutes) ParsePlanned(string? planned)
    {
        var parts = planned?.Split('–');
        if (parts is [var a, var b] && TimeOnly.TryParseExact(a, "HH:mm", out var s) && TimeOnly.TryParseExact(b, "HH:mm", out var e))
        {
            var minutes = (int)(e - s).TotalMinutes;
            return (a, minutes == 0 ? 24 * 60 : minutes);
        }
        return ("08:00", 9 * 60);
    }

    public async Task SetExcusedAsync(AttendanceCellV2 cell, bool paid)
    {
        if (!CanEdit || await AskNoteAsync(Plain(paid ? Strings.MenuExcusedPaid : Strings.MenuExcusedUnpaid), cell) is not { } note)
            return;
        await DayChangeAsync(() => V2EmployeeDays.SetExcusedAsync(_api, cell.Row.EmployeeId, cell.Date, paid, note));
    }

    public async Task ClearDayAsync(AttendanceCellV2 cell)
    {
        if (!CanEdit || await AskNoteAsync(Plain(Strings.MenuRemoveOverride), cell) is not { } note)
            return;
        await DayChangeAsync(() => V2EmployeeDays.ClearAsync(_api, cell.Row.EmployeeId, cell.Date, note));
    }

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
        OnPropertyChanged(nameof(MonthLabel));
        BranchFilters[0] = new BranchOption(null, Strings.BranchAll);
        if (BranchFilters.Count > 1)
            BranchFilters[^1] = new BranchOption(Guid.Empty, Strings.BranchUnassigned);
        if (BranchFilter?.Id is null)
            BranchFilter = BranchFilters[0];
        _headersFor = null;
        foreach (var p in Pending)
            p.RefreshTexts();
        PendingTitle = Strings.IssuesTitle(Pending.Count);
        TodayPanel.Build();
        _ = LoadAsync(); // katak maslahatlari, hafta kunlari — joriy tilda
    }

    public void Dispose() => TodayPanel.Dispose();
}
