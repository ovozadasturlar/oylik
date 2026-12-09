using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.ViewModels;
using UiTheme = Oylik.Core.Domain.UiTheme;

namespace Oylik.Desktop.V2;

/// <summary>Sozlamalar → Tarmoqlar: nom shu yerda (Enter / fokus chiqishi), tartib ↑ ↓.</summary>
public sealed partial class BranchRowV2(SettingsPageViewModel parent, BranchDto dto) : ObservableObject
{
    public BranchDto Dto { get; set; } = dto;
    [ObservableProperty] private string _nameText = dto.Name;
    [ObservableProperty] private bool _canMoveUp;
    [ObservableProperty] private bool _canMoveDown;

    public Task CommitAsync() => parent.RenameBranchAsync(this);

    [RelayCommand]
    private Task MoveUp() => parent.MoveBranchAsync(this, -1);

    [RelayCommand]
    private Task MoveDown() => parent.MoveBranchAsync(this, +1);

    /// <summary>Server tekshiradi: xodimi (yoki oylarda qatori) bor tarmoq o'chmaydi.</summary>
    [RelayCommand]
    private Task Delete() => parent.DeleteBranchAsync(this);
}

/// <summary>Sozlamalar → Ish jadvallari: bitta shablon (biriktirilgani o'chirilmaydi).</summary>
public sealed partial class ScheduleRowV2(SettingsPageViewModel parent, ScheduleDto dto) : ObservableObject
{
    public ScheduleDto Dto { get; } = dto;
    public string Name => Strings.ScheduleName(V2Schedules.ToDomain(Dto));
    public string Summary => Strings.ScheduleSummary(V2Schedules.ToDomain(Dto));
    public bool CanDelete => !Dto.InUse;

    [RelayCommand]
    private Task Edit() => parent.EditScheduleAsync(Dto, null);

    [RelayCommand]
    private Task Copy() => parent.EditScheduleAsync(null, Dto);

    [RelayCommand]
    private Task Delete() => parent.DeleteScheduleAsync(this);
}

/// <summary>Sozlamalar → Hisoblar: rol va faollik shu yerda (darhol saqlanadi), parol va sessiyalar — tugmalar bilan.</summary>
public sealed partial class UserRowV2 : ObservableObject
{
    private readonly SettingsPageViewModel _parent;
    private bool _loading;

    public UserRowV2(SettingsPageViewModel parent, UserDto dto, int sessions, bool isSelf)
    {
        _parent = parent;
        IsSelf = isSelf;
        Update(dto, sessions);
    }

    public UserDto Dto { get; private set; } = null!;
    public bool IsSelf { get; }
    public string Login => IsSelf ? $"{Dto.Login} {Strings.YouMark}" : Dto.Login;
    public string Name => Dto.Name;
    public int Sessions { get; private set; }
    public string SessionsText => Strings.SessionsCount(Sessions);
    public bool CanCloseSessions => Sessions > 0;
    public IReadOnlyList<RoleOption> Roles => _parent.Roles;

    [ObservableProperty] private RoleOption? _role;
    [ObservableProperty] private bool _isActive;

    public void Update(UserDto dto, int sessions)
    {
        _loading = true;
        Dto = dto;
        Sessions = sessions;
        Role = _parent.Roles.First(r => r.Role == dto.Role);
        IsActive = dto.IsActive;
        _loading = false;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Til almashdi — rol nomlari (ComboBox tanlovi qayta beriladi).</summary>
    public void RefreshTexts()
    {
        _loading = true;
        OnPropertyChanged(nameof(Roles));
        Role = _parent.Roles.First(r => r.Role == Dto.Role);
        _loading = false;
        OnPropertyChanged(nameof(Login));
        OnPropertyChanged(nameof(SessionsText));
    }

    partial void OnRoleChanged(RoleOption? value)
    {
        if (!_loading && value is not null && value.Role != Dto.Role)
            _ = _parent.UpdateUserAsync(this, new UpdateUserRequest(Role: value.Role, RowVersion: Dto.RowVersion));
    }

    partial void OnIsActiveChanged(bool value)
    {
        if (!_loading && value != Dto.IsActive)
            _ = _parent.UpdateUserAsync(this, new UpdateUserRequest(IsActive: value, RowVersion: Dto.RowVersion));
    }

    [RelayCommand]
    private Task SetPassword() => _parent.SetPasswordAsync(this);

    [RelayCommand]
    private Task CloseSessions() => _parent.CloseSessionsAsync(this);
}

/// <summary>Sozlamalar → Face ID terminallar (faqat ko'rish): katta nom, model · seriya · IP, holat, soat farqi.</summary>
public sealed class TerminalRowV2(TerminalViewDto view, TimeZoneInfo zone)
{
    public TerminalViewDto View { get; } = view;
    public string Title => View.Config.Name;
    public string Details => string.Join(" · ", new[] { View.Config.Model, View.Config.Serial, View.Config.LastIp }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public bool IsOnline => View.Status?.Online == true;
    public bool IsOffline => !IsOnline;
    public string StateText => IsOnline ? Strings.TerminalOnline : Strings.TerminalOffline;
    public string StatusText => string.Join(" · ", new[]
    {
        View.Status?.LastSeenAt is { } at ? Strings.TerminalSeen(TimeZoneInfo.ConvertTime(at, zone)) : null,
        View.Status is { } s ? Strings.TerminalUsers(s.UsersCount, s.FacesCount) : null,
        View.Config.Enabled ? null : Strings.TerminalDisabledMark,
        View.OwnerAgentName is { Length: > 0 } agent ? Strings.TerminalAgent(agent) : null,
    }.Where(t => t is not null));
    public string? DriftText => View.Status?.ClockDriftSec is { } d && d != 0 ? Strings.TerminalDrift(d) : null;
    public bool HasDrift => DriftText is not null;
    /// <summary>A12: 60 s dan ortiq farq — ogohlantirish rangi.</summary>
    public bool DriftWarn => View.Status?.ClockDriftSec is { } d && Math.Abs(d) > 60;
}

/// <summary>B2.8: bog'langan telefon (v1 /api/devices, o'rnatma kaliti bilan).</summary>
public sealed class DeviceRowV2(DeviceDto dto, TimeZoneInfo zone, Func<DeviceRowV2, Task> deactivate)
{
    public DeviceDto Dto { get; } = dto;
    public string Name => Dto.Name is { Length: > 0 } n ? n : Strings.UnknownDevice;
    public string PairedText => Strings.DevicePaired(TimeZoneInfo.ConvertTime(Dto.PairedAt, zone));
    public string LastSeenText => Dto.LastSeenAt is { } at ? Strings.DeviceLastSeen(TimeZoneInfo.ConvertTime(at, zone)) : "";
    public bool IsActive => Dto.IsActive;
    public string StateText => Dto.IsActive ? Strings.DeviceActive : Strings.DeviceInactive;
    private IAsyncRelayCommand? _deactivate;
    public IAsyncRelayCommand DeactivateCommand => _deactivate ??= new AsyncRelayCommand(() => deactivate(this));
}

/// <summary>
/// B4 (1h): mashina kaliti (kompyuter yoki agent) — Sozlamalar → «Kompyuterlar» (GET /api/v2/admin/keys). Joriy kalitda «Bekor qilish»
/// yo'q (server ham 409 beradi — Admin o'zini qulflab qo'ymasin); bekor qilingan — qaytarib bo'lmaydi, tugma yo'q.
/// </summary>
/// <param name="now">Ro'yxat olingan payt — onlayn/oflayn shunga nisbatan (<see cref="OnlineWithin"/>).</param>
public sealed class ComputerRowV2(ApiKeyDto dto, TimeZoneInfo zone, DateTimeOffset now, Func<ComputerRowV2, Task> revoke)
{
    /// <summary>
    /// 0.3.4: shu muddat ichida aloqa bo'lgan kalit — «onlayn». Server LastSeenAt'ni kalitga daqiqada bir marta yozadi: agent har 3 s so'rov
    /// yuboradi, desktop esa hub orqali ulangan bo'lsa server o'zi yangilaydi (30 s ritm) — aloqadagi kompyuterda ≤ ~1,5 daqiqa eski.
    /// </summary>
    public static readonly TimeSpan OnlineWithin = TimeSpan.FromMinutes(3);

    public ApiKeyDto Dto { get; } = dto;
    public string Name => Dto.Name;
    public string KindText => Dto.Kind == ClientKind.Agent ? Strings.ComputerKindAgent : Strings.ComputerKindDesktop;
    public bool IsOnline => Dto.LastSeenAt is { } at && now - at <= OnlineWithin;

    /// <summary>Bekor qilingan / shu kompyuter — avvalgidek; boshqalari: «onlayn» yoki «oflayn · oxirgi aloqa …».</summary>
    public string StateText => Dto.IsRevoked ? Strings.ComputerRevoked
        : Dto.IsCurrent ? Strings.ComputerCurrent
        : IsOnline ? Strings.ComputerOnline
        : Dto.LastSeenAt is { } at ? Strings.ComputerOffline(TimeZoneInfo.ConvertTime(at, zone))
        : Strings.ComputerOfflineNeverSeen;

    public string AddedText => Strings.ComputerAdded(TimeZoneInfo.ConvertTime(Dto.CreatedAt, zone));
    public string LastSeenText => Dto.LastSeenAt is { } at ? Strings.DeviceLastSeen(TimeZoneInfo.ConvertTime(at, zone)) : Strings.ComputerNeverSeen;

    /// <summary>Alohida «Oxirgi: …» — faqat bekor qilingan va shu kompyuter qatorida (boshqalarida holat matnida bor).</summary>
    public bool ShowLastSeen => Dto.IsRevoked || Dto.IsCurrent;
    public bool IsCurrent => Dto.IsCurrent;
    public bool IsRevoked => Dto.IsRevoked;
    public bool CanRevoke => !Dto.IsRevoked && !Dto.IsCurrent;
    private IAsyncRelayCommand? _revoke;
    public IAsyncRelayCommand RevokeCommand => _revoke ??= new AsyncRelayCommand(() => revoke(this));
}

/// <summary>
/// B2.5 Sozlamalar (TZ 5.6, faqat Admin): Ko'rinish (lokal), Korxona va siyosat (H5, H7, H12; PUT RowVersion bilan), Tarmoqlar,
/// Ish jadvallari (H1 tahrir oynasi), Hisoblar (rol, faollik, parol, sessiyalar), Face ID terminallar (faqat ko'rish — sozlama agentda),
/// Server ulanishi (6.1 manzillar, holat). Turtkilar: Settings, Schedules, Users, Terminals.
/// </summary>
public sealed partial class SettingsPageViewModel : ObservableObject, IDisposable
{
    private readonly IOylikApi _api;
    private readonly Func<IDialogs?> _dialogs;
    private readonly ShellViewModel? _shell;
    private ServerSettings? _server;
    private readonly TimeZoneInfo _zone;
    private readonly TimeProvider _clock;
    private readonly Action<Action> _ui;
    private SettingsDto? _settings;
    private bool _loadingSettings;
    private int _version;

    public SettingsPageViewModel(IOylikApi api, Func<IDialogs?> dialogs, ShellViewModel? shell = null, ServerSettings? server = null,
        Guid? selfUserId = null, TimeZoneInfo? zone = null, Action<Action>? ui = null, TimeProvider? clock = null)
    {
        _ui = ui ?? (a => a());
        _clock = clock ?? TimeProvider.System;
        _api = api;
        _dialogs = dialogs;
        _shell = shell;
        _server = server;
        SelfUserId = selfUserId;
        _zone = zone ?? TimeZoneInfo.Local;
        _api.StateChanged += OnApiState;
        _api.RealtimeChanged += OnRealtime;
        Realtime = (_api as OylikApi)?.RealtimeState ?? RealtimeState.Off;
        RebuildOptions();
    }

    public Guid? SelfUserId { get; }

    private void OnApiState(ApiState _) => _ui(() => OnPropertyChanged(nameof(ServerStateText)));
    private void OnRealtime(RealtimeState state) => _ui(() => Realtime = state);

    public void Dispose()
    {
        _api.StateChanged -= OnApiState;
        _api.RealtimeChanged -= OnRealtime;
    }

    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _info;

    // ---------- Ko'rinish (lokal, ui.json) ----------

    public IReadOnlyList<string> LanguageNames => Strings.LanguageNames;

    public int LanguageIndex
    {
        get => _shell?.LanguageIndex ?? (int)Strings.Language;
        set
        {
            if (_shell is not null)
                _shell.LanguageIndex = value;
            OnPropertyChanged();
        }
    }

    public bool IsLightTheme
    {
        get => _shell?.Theme == UiTheme.Light;
        set { if (value) SetTheme(UiTheme.Light); }
    }

    public bool IsDarkTheme
    {
        get => _shell?.Theme == UiTheme.Dark;
        set { if (value) SetTheme(UiTheme.Dark); }
    }

    public bool IsSystemTheme
    {
        get => _shell?.Theme == UiTheme.System;
        set { if (value) SetTheme(UiTheme.System); }
    }

    private void SetTheme(UiTheme theme)
    {
        _shell?.SetTheme(theme);
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsSystemTheme));
    }

    // ---------- Korxona va siyosat ----------

    public IReadOnlyList<string> OvertimeOptions { get; private set; } = [];
    public IReadOnlyList<RoleOption> Roles { get; private set; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _companyName = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private decimal? _daysInMonth;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private decimal? _hoursPerDay;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private bool _quickEntry;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private decimal? _graceMinutes;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty), nameof(HasOvertimeValue))] private int _overtimeIndex;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private decimal? _overtimeValue;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private decimal? _greenPercent;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private decimal? _yellowPercent;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private decimal? _absentAfterMinutes;

    public bool HasOvertimeValue => OvertimeIndex > 0;

    /// <summary>Kiritilgan, lekin saqlanmagan o'zgarish bor — turtki maydonlarni ustidan yozmaydi.</summary>
    public bool IsDirty => _settings is { } s && !_loadingSettings && BuildRequest() is var r
        && (r.CompanyName != s.CompanyName || r.DaysInMonth != s.DaysInMonth || r.HoursPerDay != s.HoursPerDay || r.QuickEntry != s.QuickEntry
            || r.Policy != s.Policy);

    private void ShowSettings(SettingsDto s)
    {
        _settings = s;
        _loadingSettings = true;
        CompanyName = s.CompanyName;
        DaysInMonth = s.DaysInMonth;
        HoursPerDay = s.HoursPerDay;
        QuickEntry = s.QuickEntry;
        GraceMinutes = s.Policy.GraceMinutes;
        OvertimeIndex = (int)s.Policy.OvertimeMode;
        OvertimeValue = s.Policy.OvertimeMode switch
        {
            OvertimeMode.Coefficient => s.Policy.OvertimeCoefficient ?? 1m,
            OvertimeMode.HourlyRate => s.Policy.OvertimeHourlyRate ?? 0,
            _ => null,
        };
        GreenPercent = s.Policy.GreenPercent ?? 95;
        YellowPercent = s.Policy.YellowPercent ?? 75;
        AbsentAfterMinutes = s.Policy.AbsentAfterMinutes ?? 60;
        _loadingSettings = false;
        OnPropertyChanged(nameof(IsDirty));
    }

    private UpdateSettingsRequest BuildRequest()
    {
        var mode = (OvertimeMode)Math.Clamp(OvertimeIndex, 0, 2);
        var policy = new SettingsPolicyDto(
            (int)(GraceMinutes ?? 0),
            mode,
            mode == OvertimeMode.Coefficient ? OvertimeValue ?? 1m : null,
            mode == OvertimeMode.HourlyRate ? (long)(OvertimeValue ?? 0) : null,
            (int)(GreenPercent ?? 95),
            (int)(YellowPercent ?? 75),
            (int)(AbsentAfterMinutes ?? 60));
        return new UpdateSettingsRequest(CompanyName.Trim(), (int)(DaysInMonth ?? 0), (int)(HoursPerDay ?? 0), QuickEntry, policy, _settings?.RowVersion ?? "");
    }

    [RelayCommand]
    public async Task SaveSettingsAsync()
    {
        Info = null;
        try
        {
            ShowSettings(await _api.PutAsync<SettingsDto>(ApiV2.Routes.Settings, BuildRequest()));
            Error = null;
            Info = Strings.SettingsSaved;
        }
        catch (ServerUnavailableException)
        {
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.RowConflict)
        {
            await LoadSettingsAsync(force: true);
            Error = Strings.SettingsConflict;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
    }

    [RelayCommand]
    private Task RevertSettings() => LoadSettingsAsync(force: true);

    private async Task LoadSettingsAsync(bool force)
    {
        if (!force && IsDirty)
            return;
        await RunAsync(async () =>
        {
            var s = await _api.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
            if (force || !IsDirty)
                ShowSettings(s);
        });
    }

    // ---------- Tarmoqlar ----------

    public ObservableCollection<BranchRowV2> Branches { get; } = [];

    private void ShowBranches(IEnumerable<BranchDto> branches)
    {
        var ordered = branches.OrderBy(b => b.SortOrder).ThenBy(b => b.Name, Core.Domain.NameComparer.Instance).ToList();
        var byId = Branches.ToDictionary(b => b.Dto.Id);
        Branches.Clear();
        foreach (var b in ordered)
        {
            if (byId.TryGetValue(b.Id, out var row))
            {
                if (row.NameText == row.Dto.Name)
                    row.NameText = b.Name; // 3c: yozilgan, hali saqlanmagan nom (Enter/fokus chiqishigacha) ustidan yozilmaydi
                row.Dto = b;
            }
            else
                row = new BranchRowV2(this, b);
            Branches.Add(row);
        }
        for (var i = 0; i < Branches.Count; i++)
        {
            Branches[i].CanMoveUp = i > 0;
            Branches[i].CanMoveDown = i < Branches.Count - 1;
        }
    }

    private Task ReloadBranchesAsync() => RunAsync(async () => ShowBranches(await _api.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches)));

    [RelayCommand]
    public async Task AddBranchAsync()
    {
        if (_dialogs() is not { } dialogs || await dialogs.PromptAsync(Strings.NewBranchTitle, Strings.NewBranchPrompt) is not { } name
            || string.IsNullOrWhiteSpace(name))
            return;
        if (await RunAsync(() => _api.PostAsync<BranchDto>(ApiV2.Routes.Branches, new CreateBranchRequest(name.Trim()))))
            await ReloadBranchesAsync();
    }

    internal async Task RenameBranchAsync(BranchRowV2 row)
    {
        var name = row.NameText.Trim();
        if (name == row.Dto.Name)
            return;
        if (name.Length == 0)
        {
            row.NameText = row.Dto.Name;
            return;
        }
        BranchDto? saved = null;
        var ok = await RunAsync(async () =>
            saved = await _api.PatchAsync<BranchDto>(ApiV2.Routes.Branch(row.Dto.Id), new UpdateBranchRequest(Name: name, RowVersion: row.Dto.RowVersion)));
        if (!ok)
            row.NameText = row.Dto.Name;
        else if (saved is not null)
        {
            row.Dto = saved; // saqlangan nom endi «tahrirda» emas — keyingi qayta o'qish uni yangilay oladi
            row.NameText = saved.Name;
        }
        await KeepErrorAsync(ok, ReloadBranchesAsync);
    }

    /// <summary>Qo'shni bilan SortOrder almashadi (ikki PATCH); teng tartib bo'lsa — indeks bo'yicha qayta raqamlanadi.</summary>
    internal async Task DeleteBranchAsync(BranchRowV2 row)
    {
        if (_dialogs() is not { } dialogs || !await dialogs.ConfirmAsync(Strings.ConfirmDeleteBranch(row.Dto.Name), defaultNo: true))
            return;
        try
        {
            await _api.DeleteAsync(ApiV2.Routes.Branch(row.Dto.Id));
            Error = null;
        }
        catch (ServerUnavailableException)
        {
            return;
        }
        catch (ApiException ex)
        {
            Error = ex.Detail == nameof(Core.Domain.DomainError.BranchInUse) ? Strings.BranchInUseV2(row.Dto.Name) : V2Errors.Text(ex);
        }
        await KeepErrorAsync(Error is null, ReloadBranchesAsync);
    }

    internal async Task MoveBranchAsync(BranchRowV2 row, int delta)
    {
        var i = Branches.IndexOf(row);
        var j = i + delta;
        if (i < 0 || j < 0 || j >= Branches.Count)
            return;
        var other = Branches[j];
        var (a, b) = row.Dto.SortOrder != other.Dto.SortOrder ? (other.Dto.SortOrder, row.Dto.SortOrder) : (j + 1, i + 1);
        var ok = await RunAsync(async () =>
        {
            await _api.PatchAsync<BranchDto>(ApiV2.Routes.Branch(row.Dto.Id), new UpdateBranchRequest(SortOrder: a, RowVersion: row.Dto.RowVersion));
            await _api.PatchAsync<BranchDto>(ApiV2.Routes.Branch(other.Dto.Id), new UpdateBranchRequest(SortOrder: b, RowVersion: other.Dto.RowVersion));
        });
        await KeepErrorAsync(ok, ReloadBranchesAsync);
    }

    // ---------- Ish jadvallari ----------

    public ObservableCollection<ScheduleRowV2> Schedules { get; } = [];

    private void ShowSchedules(IEnumerable<ScheduleDto> schedules)
    {
        Schedules.Clear();
        foreach (var s in schedules)
            Schedules.Add(new ScheduleRowV2(this, s));
    }

    private Task ReloadSchedulesAsync() => RunAsync(async () => ShowSchedules(await _api.GetAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules)));

    [RelayCommand]
    private Task AddSchedule() => EditScheduleAsync(null, null);

    /// <summary>Oyna (testda — <see cref="ScheduleEditor"/> orqali almashtiriladi).</summary>
    internal async Task EditScheduleAsync(ScheduleDto? original, ScheduleDto? template)
    {
        var vm = new V2ScheduleEditViewModel(_api, original, template);
        if (ScheduleEditor is not null)
            await ScheduleEditor(vm);
        else if (_dialogs() is { } dialogs)
            await dialogs.ShowDialogAsync(new V2ScheduleEditWindow { DataContext = vm });
        if (vm.Saved is not null)
            await ReloadSchedulesAsync();
    }

    /// <summary>Testlar uchun: oyna o'rniga shu funksiya chaqiriladi.</summary>
    public Func<V2ScheduleEditViewModel, Task>? ScheduleEditor { get; set; }

    internal async Task DeleteScheduleAsync(ScheduleRowV2 row)
    {
        if (!row.CanDelete || _dialogs() is not { } dialogs || !await dialogs.ConfirmAsync(Strings.ConfirmDeleteSchedule(row.Name), defaultNo: true))
            return;
        if (await RunAsync(() => _api.DeleteAsync(ApiV2.Routes.Schedule(row.Dto.Id))))
            await ReloadSchedulesAsync();
    }

    // ---------- Hisoblar ----------

    public ObservableCollection<UserRowV2> Users { get; } = [];
    private List<SessionDto> _sessions = [];

    private void ShowUsers(IEnumerable<UserDto> users, List<SessionDto> sessions)
    {
        _sessions = sessions;
        var byId = Users.ToDictionary(u => u.Dto.Id);
        Users.Clear();
        foreach (var u in users.OrderByDescending(u => u.IsActive).ThenBy(u => u.Role).ThenBy(u => u.Login, StringComparer.OrdinalIgnoreCase))
        {
            var count = sessions.Count(s => s.UserId == u.Id);
            if (byId.TryGetValue(u.Id, out var row))
                row.Update(u, count);
            else
                row = new UserRowV2(this, u, count, u.Id == SelfUserId);
            Users.Add(row);
        }
    }

    private Task ReloadUsersAsync() => RunAsync(async () =>
    {
        var users = _api.GetAsync<List<UserDto>>(ApiV2.Routes.Users);
        var sessions = _api.GetAsync<List<SessionDto>>(ApiV2.Routes.Sessions);
        await Task.WhenAll(users, sessions);
        ShowUsers(users.Result, sessions.Result);
    });

    /// <summary>Testlar uchun: «Yangi hisob» oynasi o'rniga.</summary>
    public Func<V2NewUserViewModel, Task>? NewUserEditor { get; set; }

    [RelayCommand]
    public async Task AddUserAsync()
    {
        var vm = new V2NewUserViewModel(_api);
        if (NewUserEditor is not null)
            await NewUserEditor(vm);
        else if (_dialogs() is { } dialogs)
            await dialogs.ShowDialogAsync(new V2NewUserWindow { DataContext = vm });
        if (vm.Created is not null)
            await ReloadUsersAsync();
    }

    /// <summary>Rol yoki faollik: xato bo'lsa (masalan, oxirgi Admin) — qator serverdagi holatga qaytadi.</summary>
    internal async Task UpdateUserAsync(UserRowV2 row, UpdateUserRequest request)
    {
        var ok = await RunAsync(() => _api.PatchAsync<UserDto>(ApiV2.Routes.User(row.Dto.Id), request));
        await KeepErrorAsync(ok, ReloadUsersAsync);
        if (Users.FirstOrDefault(u => u.Dto.Id == row.Dto.Id) is { } fresh && !ReferenceEquals(fresh, row))
            row.Update(fresh.Dto, fresh.Sessions);
    }

    /// <summary>Testlar uchun: parol oynasi o'rniga (<see cref="NewUserEditor"/> kabi).</summary>
    public Func<V2PasswordViewModel, Task>? PasswordEditor { get; set; }

    /// <summary>B4 (1i): parol oynasi — o'z hisobi joriy parol bilan, boshqa hisob (Admin) — joriy parolsiz; yangi parol takrori bilan.</summary>
    internal async Task SetPasswordAsync(UserRowV2 row)
    {
        var vm = new V2PasswordViewModel(_api, row.Dto, row.IsSelf);
        if (PasswordEditor is not null)
            await PasswordEditor(vm);
        else if (_dialogs() is { } dialogs)
            await dialogs.ShowDialogAsync(new V2PasswordWindow { DataContext = vm });
        if (!vm.Changed)
            return;
        Info = Strings.PasswordChanged(row.Dto.Login);
        await KeepErrorAsync(true, ReloadUsersAsync);
    }

    internal async Task CloseSessionsAsync(UserRowV2 row)
    {
        var sessions = _sessions.Where(s => s.UserId == row.Dto.Id).ToList();
        if (sessions.Count == 0 || _dialogs() is not { } dialogs
            || !await dialogs.ConfirmAsync(Strings.ConfirmCloseSessions(row.Dto.Login, sessions.Count), defaultNo: true))
            return;
        var ok = await RunAsync(async () =>
        {
            foreach (var s in sessions)
                await _api.DeleteAsync(ApiV2.Routes.Session(s.Id));
        });
        await KeepErrorAsync(ok, ReloadUsersAsync);
    }

    // ---------- Terminallar (faqat ko'rish) ----------

    public ObservableCollection<TerminalRowV2> Terminals { get; } = [];
    [ObservableProperty] private bool _hasNoTerminals;

    private void ShowTerminals(IEnumerable<TerminalViewDto> terminals)
    {
        Terminals.Clear();
        foreach (var t in terminals.OrderBy(t => t.Config.Name, StringComparer.CurrentCultureIgnoreCase))
            Terminals.Add(new TerminalRowV2(t, _zone));
        HasNoTerminals = Terminals.Count == 0;
    }

    private Task ReloadTerminalsAsync() => RunAsync(async () => ShowTerminals(await _api.GetAsync<List<TerminalViewDto>>(ApiV2.Routes.Terminals)));

    // ---------- B2.8: Ulanish kodi (agent, ikkinchi kompyuter) va telefonlar — o'rnatma kaliti bilan v1 endpointlar ----------

    /// <summary>Kalitli so'rovlar faqat haqiqiy klientda (test soxtalarida — bloklar yashirin).</summary>
    private OylikApi? KeyApi => _api as OylikApi;
    public bool HasKeyApi => KeyApi is not null;

    /// <summary>Buferga nusxalash (SettingsPage beradi — TopLevel.Clipboard; testda soxtasi).</summary>
    public Func<string, Task>? CopyToClipboard { get; set; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasJoinCode))] private string? _joinCodeValue;
    [ObservableProperty] private string? _joinCodeUntil;
    /// <summary>B4 (1c): kod kim uchun («Agent uchun» / «Kompyuter uchun») — server javobidagi tur.</summary>
    [ObservableProperty] private string? _joinCodeKindText;
    public bool HasJoinCode => JoinCodeValue is not null;

    [RelayCommand]
    private Task CreateAgentJoinCodeAsync() => CreateJoinCodeAsync(ClientKind.Agent);

    [RelayCommand]
    private Task CreateDesktopJoinCodeAsync() => CreateJoinCodeAsync(ClientKind.Desktop);

    /// <summary>A1 (0.3.5): kompyuter va agent kodi — faqat Admin; server 403 bersa (rol sessiya davomida o'zgargan) — aniq matn.</summary>
    private async Task CreateJoinCodeAsync(ClientKind kind)
    {
        if (KeyApi is not { } api)
            return;
        try
        {
            var res = await api.CreateJoinCodeAsync(kind);
            JoinCodeValue = res.Code;
            JoinCodeKindText = res.Kind == ClientKind.Agent ? Strings.JoinCodeForAgent : Strings.JoinCodeForDesktop;
            JoinCodeUntil = Strings.JoinCodeValidUntil(TimeZoneInfo.ConvertTime(res.ExpiresAt, _zone));
            Error = null;
        }
        catch (NoPermissionException)
        {
            Error = Strings.JoinCodeAdminOnly;
        }
        catch (ServerUnavailableException)
        {
            // qobiq qatlami
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
    }

    [RelayCommand]
    private async Task CopyJoinCodeAsync()
    {
        if (JoinCodeValue is { } code && CopyToClipboard is { } copy)
            await copy(Strings.JoinCopyText(InstallationIdText, code));
    }

    /// <summary>Faol telefonlar (sukut bo'yicha ko'rinadi).</summary>
    public ObservableCollection<DeviceRowV2> Devices { get; } = [];

    /// <summary>0.3.5: uzilgan telefonlar — ro'yxat ostida yig'ilgan («Uzilganlar · N», bosilsa ochiladi).</summary>
    public ObservableCollection<DeviceRowV2> InactiveDevices { get; } = [];

    /// <summary>Faol telefon yo'q (uzilganlari bo'lishi mumkin — ular yig'ilgan).</summary>
    [ObservableProperty] private bool _hasNoDevices = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(InactiveDevicesHeader))] private bool _showInactiveDevices;
    public bool HasInactiveDevices => InactiveDevices.Count > 0;
    public string InactiveDevicesHeader => GroupHeader(Strings.InactiveDevicesGroup(InactiveDevices.Count), ShowInactiveDevices);

    [RelayCommand]
    private void ToggleInactiveDevices() => ShowInactiveDevices = !ShowInactiveDevices;

    /// <summary>Yig'iladigan guruh sarlavhasi: ▸ yopiq, ▾ ochiq.</summary>
    private static string GroupHeader(string text, bool open) => (open ? "▾ " : "▸ ") + text;

    /// <summary>Oxirgi ko'rsatilgan telefon QR'i (test va jurnal uchun).</summary>
    public PairingQrPayload? LastPhoneQr { get; private set; }

    /// <summary>
    /// 0.3.5: terminal qatorlari (agent yaratgan, eski bazadan ko'chirishdagi «Terminal (ko'chirilgan)») telefon emas — ko'rsatilmaydi
    /// (Davomat'dagi manba nomi serverdan, bunga bog'liq emas). Faollari — ro'yxatda, uzilganlari — yig'ilgan guruhda.
    /// </summary>
    public void ShowDevices(IEnumerable<DeviceDto> devices)
    {
        Devices.Clear();
        InactiveDevices.Clear();
        foreach (var d in devices.Where(d => !d.IsTerminal).OrderBy(d => d.PairedAt))
            (d.IsActive ? Devices : InactiveDevices).Add(new DeviceRowV2(d, _zone, DeactivateDeviceAsync));
        HasNoDevices = Devices.Count == 0;
        OnPropertyChanged(nameof(HasInactiveDevices));
        OnPropertyChanged(nameof(InactiveDevicesHeader));
    }

    private Task ReloadDevicesAsync() => KeyApi is { } api
        ? RunAsync(async () => { var list = await api.GetDevicesAsync(); _ui(() => ShowDevices(list)); })
        : Task.CompletedTask;

    /// <summary>Telefonni bog'lash: 10 daqiqalik kod → QR (eski format — telefon ilovasi o'qiydi), so'ng ro'yxat yangilanadi.</summary>
    [RelayCommand]
    private async Task ShowPhoneQrAsync()
    {
        if (KeyApi is not { } api || _server is null)
            return;
        PairingCodeResponse? code = null;
        if (!await RunAsync(async () => code = await api.CreatePairingCodeAsync()) || code is null)
            return;
        var payload = LanAddress.PhoneQr(_server.LocalUrl, _server.GlobalUrl, _server.InstallationId, code.Code, LanAddress.Current());
        LastPhoneQr = payload;
        if (_dialogs() is { } dialogs)
            await dialogs.ShowDialogAsync(new Views.PairingQrWindow(JsonSerializer.Serialize(payload, Api.Json), payload, code.ExpiresAt));
        await ReloadDevicesAsync();
    }

    private async Task DeactivateDeviceAsync(DeviceRowV2 row)
    {
        if (KeyApi is not { } api || _dialogs() is not { } dialogs || !await dialogs.ConfirmAsync(Strings.ConfirmDeactivateDevice(row.Name), defaultNo: true))
            return;
        if (await RunAsync(() => api.DeactivateDeviceAsync(row.Dto.Id)))
            await ReloadDevicesAsync();
    }

    // ---------- B4 (1h): Kompyuterlar — mashina kalitlari (Admin; o'tkazish yo'riqnomasi §1.9/§1.10) ----------

    /// <summary>Faol kalitlar (sukut bo'yicha ko'rinadi).</summary>
    public ObservableCollection<ComputerRowV2> Computers { get; } = [];

    /// <summary>0.3.5: bekor qilingan kalitlar (tarix) — ro'yxat ostida yig'ilgan («Bekor qilinganlar · N», bosilsa ochiladi).</summary>
    public ObservableCollection<ComputerRowV2> RevokedComputers { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(RevokedComputersHeader))] private bool _showRevokedComputers;
    public bool HasRevokedComputers => RevokedComputers.Count > 0;
    public string RevokedComputersHeader => GroupHeader(Strings.RevokedComputersGroup(RevokedComputers.Count), ShowRevokedComputers);

    [RelayCommand]
    private void ToggleRevokedComputers() => ShowRevokedComputers = !ShowRevokedComputers;

    /// <summary>Server tartibi (faollari oldin, qo'shilgan vaqti bo'yicha) har guruh ichida saqlanadi.</summary>
    public void ShowComputers(IEnumerable<ApiKeyDto> keys)
    {
        Computers.Clear();
        RevokedComputers.Clear();
        var now = _clock.GetUtcNow();
        foreach (var k in keys)
            (k.IsRevoked ? RevokedComputers : Computers).Add(new ComputerRowV2(k, _zone, now, RevokeComputerAsync));
        OnPropertyChanged(nameof(HasRevokedComputers));
        OnPropertyChanged(nameof(RevokedComputersHeader));
    }

    private Task ReloadComputersAsync() =>
        RunAsync(async () => { var list = await _api.GetAsync<List<ApiKeyDto>>(ApiV2.Routes.AdminKeys); _ui(() => ShowComputers(list)); });

    /// <summary>
    /// 0.3.4: sahifaga qaytildi (qobiq chaqiradi) — «Kompyuterlar» qayta o'qiladi: holat (onlayn/oflayn) eskirmasin va turtki yetmagan
    /// bo'lsa ham yangi ulangan agent/kompyuter ko'rinsin.
    /// </summary>
    public Task OnShownAgainAsync() => ReloadComputersAsync();

    /// <summary>Bekor qilish — tasdiq bilan (qaytarib bo'lmaydi: kalit 401, sessiyalari yopiladi; qayta ulash — yangi ulanish kodi).</summary>
    internal async Task RevokeComputerAsync(ComputerRowV2 row)
    {
        if (!row.CanRevoke || _dialogs() is not { } dialogs || !await dialogs.ConfirmAsync(Strings.ConfirmRevokeComputer(row.Name), defaultNo: true))
            return;
        var ok = await RunAsync(() => _api.PostAsync(ApiV2.Routes.RevokeKey(row.Dto.Id), null));
        if (ok)
            Info = Strings.ComputerRevokedInfo(row.Name);
        await KeepErrorAsync(ok, ReloadComputersAsync);
    }

    // ---------- Server ulanishi (6.1) ----------

    /// <summary>Manzil o'zgardi (qobiq chaqiradi) — ko'rsatiladigan manzillar va telefon QR'i yangisidan.</summary>
    public void OnServerSettingsChanged(ServerSettings server)
    {
        _server = server;
        OnPropertyChanged(nameof(LocalUrl));
        OnPropertyChanged(nameof(GlobalUrl));
    }

    public string LocalUrl => _server?.LocalUrl is { Length: > 0 } u ? u : Strings.NotSet;
    public string GlobalUrl => _server?.GlobalUrl is { Length: > 0 } u ? u : Strings.NotSet;
    public string InstallationIdText => _server?.InstallationId.ToString() ?? "—";
    public string DeviceName => _server?.DeviceName is { Length: > 0 } d ? d : Environment.MachineName;

    public string ServerStateText => _api.State switch
    {
        ApiState.Online => Strings.ServerOnline,
        ApiState.Unavailable => Strings.ServerUnavailable,
        _ => Strings.ServerChecking,
    };

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RealtimeText))] private RealtimeState _realtime;
    public string RealtimeText => Realtime == RealtimeState.Connected ? Strings.RealtimeOn : Strings.RealtimeOff;

    // ---------- Yuklash va turtkilar ----------

    public async Task LoadAsync()
    {
        var version = ++_version;
        await RunAsync(async () =>
        {
            var settings = _api.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
            var branches = _api.GetAsync<List<BranchDto>>(ApiV2.Routes.Branches);
            var schedules = _api.GetAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules);
            var users = _api.GetAsync<List<UserDto>>(ApiV2.Routes.Users);
            var sessions = _api.GetAsync<List<SessionDto>>(ApiV2.Routes.Sessions);
            var terminals = _api.GetAsync<List<TerminalViewDto>>(ApiV2.Routes.Terminals);
            var devices = KeyApi?.GetDevicesAsync() ?? Task.FromResult(new List<DeviceDto>());
            var computers = _api.GetAsync<List<ApiKeyDto>>(ApiV2.Routes.AdminKeys);
            await Task.WhenAll(settings, branches, schedules, users, sessions, terminals, devices, computers);
            if (version != _version)
                return;
            ShowDevices(devices.Result);
            ShowComputers(computers.Result);
            if (!IsDirty)
                ShowSettings(settings.Result); // 3c: to'liq qayta o'qishda yozilgan, saqlanmagan qiymatlar ustidan yozilmaydi
            ShowBranches(branches.Result);
            ShowSchedules(schedules.Result);
            ShowUsers(users.Result, sessions.Result);
            ShowTerminals(terminals.Result);
        });
    }

    public Task OnNudge(SyncNudge nudge) => nudge.Topic switch
    {
        SyncTopic.Settings => Task.WhenAll(LoadSettingsAsync(force: false), ReloadBranchesAsync()),
        SyncTopic.Schedules => ReloadSchedulesAsync(),
        SyncTopic.Users => Task.WhenAll(ReloadUsersAsync(), ReloadComputersAsync()), // kalit bekor qilinishi — Users turtkisi
        SyncTopic.Devices => Task.WhenAll(ReloadTerminalsAsync(), ReloadDevicesAsync(), ReloadComputersAsync()),
        SyncTopic.Terminals or SyncTopic.Terminal => ReloadTerminalsAsync(),
        SyncTopic.All => LoadAsync(),
        _ => Task.CompletedTask,
    };

    /// <summary>Til almashdi.</summary>
    public void RefreshTexts()
    {
        var index = OvertimeIndex;
        RebuildOptions();
        _loadingSettings = true;
        OvertimeIndex = -1;
        OvertimeIndex = index;
        _loadingSettings = false;
        foreach (var u in Users)
            u.RefreshTexts();
        ShowSchedules(Schedules.Select(s => s.Dto).ToList());
        ShowTerminals(Terminals.Select(t => t.View).ToList());
        ShowDevices(Devices.Concat(InactiveDevices).Select(d => d.Dto).ToList());
        ShowComputers(Computers.Concat(RevokedComputers).Select(c => c.Dto).ToList());
        OnPropertyChanged(nameof(LanguageIndex));
        OnPropertyChanged(nameof(ServerStateText));
        OnPropertyChanged(nameof(RealtimeText));
        OnPropertyChanged(nameof(LocalUrl));
        OnPropertyChanged(nameof(GlobalUrl));
    }

    private void RebuildOptions()
    {
        OvertimeOptions = [Strings.OvertimeNone, Strings.OvertimeMultiplier, Strings.OvertimeFixed];
        Roles = Enum.GetValues<UserRole>().Select(r => new RoleOption(r)).ToList();
        OnPropertyChanged(nameof(OvertimeOptions));
        OnPropertyChanged(nameof(Roles));
    }

    /// <summary>Amaldan keyin ro'yxat qayta o'qiladi; amal xatosi (masalan, oxirgi Admin) muvaffaqiyatli o'qish bilan o'chmasin.</summary>
    private async Task KeepErrorAsync(bool ok, Func<Task> reload)
    {
        var error = Error;
        await reload();
        if (!ok && Error is null)
            Error = error;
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
            return false; // qobiq qatlami
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
            return false;
        }
    }

    [RelayCommand]
    private void DismissError() => Error = null;
}
