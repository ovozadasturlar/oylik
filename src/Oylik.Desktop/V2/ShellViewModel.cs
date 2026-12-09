using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;

namespace Oylik.Desktop.V2;

/// <summary>v2 qobiq bo'limlari. Qorovul — faqat <see cref="Today"/>.</summary>
public enum V2Page
{
    Payroll,
    Employees,
    Attendance,
    Periods,
    Audit,
    Settings,
    Today,
}

/// <summary>Qobiq ustidagi qatlam: ish maydoni (<see cref="None"/>) yoki to'liq qoplovchi ekran.</summary>
public enum ShellOverlay
{
    None,
    Connecting,
    ServerMissing,
    UpdateApp,
    UpdateServer,
    Login,
}

public static class V2Permissions
{
    public static bool CanOpen(UserRole role, V2Page page) => role switch
    {
        UserRole.Admin => page != V2Page.Today,
        UserRole.Buxgalter => page is not (V2Page.Settings or V2Page.Today),
        UserRole.Rahbar => page is not (V2Page.Settings or V2Page.Today or V2Page.Audit), // audit — server Writers
        UserRole.Qorovul => page == V2Page.Today,
        _ => false,
    };

    public static IReadOnlyList<V2Page> PagesFor(UserRole role) => Enum.GetValues<V2Page>().Where(p => CanOpen(role, p)).ToList();
}

public sealed partial class NavItem(V2Page page) : ObservableObject
{
    public V2Page Page { get; } = page;

    [ObservableProperty] private bool _isActive;

    public string Title => Page switch
    {
        V2Page.Payroll => Strings.NavPayroll,
        V2Page.Employees => Strings.NavEmployees,
        V2Page.Attendance => Strings.NavAttendance,
        V2Page.Periods => Strings.NavPeriods,
        V2Page.Audit => Strings.NavAudit,
        V2Page.Settings => Strings.NavSettings,
        _ => Strings.NavToday,
    };

    public void RefreshTexts() => OnPropertyChanged(nameof(Title));

    /// <summary>
    /// 0.3.5: menyu belgisi — v1 qobig'idagi (Views/MainWindow) aynan o'sha chiziqli belgilar, 24×24 koordinatada (<c>Path.icon</c>:
    /// 16 px, chiziq — band matni rangida). Bugun (qorovul) — eshik. Belgisi yo'q sahifa — bo'sh satr (test ushlaydi).
    /// </summary>
    public static string IconData(V2Page page) => page switch
    {
        V2Page.Payroll => "M3,4 H21 V20 H3 Z M3,10 H21 M9,4 V20",
        V2Page.Employees => "M12,12 A4,4 0 1 0 12,4 A4,4 0 1 0 12,12 M4,21 C4,16 8,14 12,14 C16,14 20,16 20,21 Z",
        V2Page.Attendance => "M12,2 A10,10 0 1 0 12,22 A10,10 0 1 0 12,2 M11,6 H13 V12 L16,14 L15,15.5 L11,13 Z",
        V2Page.Periods => "M3,5 H21 V21 H3 Z M3,10 H21 M8,3 V7 M16,3 V7",
        V2Page.Audit => "M4,5 H20 V7 H4 Z M4,11 H15 V13 H4 Z M4,17 H11 V19 H4 Z",
        V2Page.Settings => "M12,8 A4,4 0 1 0 12,16 A4,4 0 1 0 12,8 M11,1 H13 V5 H11 Z M11,19 H13 V23 H11 Z M1,11 H5 V13 H1 Z M19,11 H23 V13 H19 Z",
        V2Page.Today => "M6,21 V3 H18 V21 M3,21 H21 M14,12 H15",
        _ => "",
    };

    private Geometry? _icon;

    public Geometry? Icon => _icon ??= IconData(Page) is { Length: > 0 } data ? Geometry.Parse(data) : null;
}

/// <summary>B2.0: hali ko'chirilmagan bo'lim (keyingi bo'laklarda o'z ViewModel'i bilan almashtiriladi).</summary>
public sealed partial class PlaceholderPage(V2Page page) : ObservableObject
{
    public V2Page Page { get; } = page;
    public string Title => new NavItem(Page).Title;
    public string Hint => Strings.V2PageSoon;

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Hint));
    }
}

/// <summary>
/// v2 qobiq (B2): server — yagona ma'lumot manbai. Holatlar: ulanish → (server yo'q | yangilansin | kirish) → ish maydoni.
/// «Server yo'q» va «sessiya tugadi» — ish maydoni USTIDAN qatlam: ochiq bo'lim va kiritilganlar xotirada qoladi (diskka yozilmaydi),
/// aloqa/kirish tiklanganda shu joydan davom etiladi. Qayta ulanish — o'zi, ortib boruvchi oraliq bilan.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    /// <summary>Qayta ulanish oraliqlari (soniya): oxirgisi takrorlanadi.</summary>
    public static readonly int[] RetryDelays = [2, 5, 10, 20, 30];

    private readonly IOylikApi _api;
    private readonly TimeProvider _clock;
    private readonly Action<Action> _ui;
    private readonly Dictionary<V2Page, object> _pages = [];
    private readonly Dictionary<V2Page, Task> _firstLoads = [];

    /// <summary>Bo'limning birinchi yuklanishi (snapshot rejimi kutadi; bo'lim ochilmagan bo'lsa — tugagan).</summary>
    public Task FirstLoadAsync(V2Page page) => _firstLoads.GetValueOrDefault(page) ?? Task.CompletedTask;
    private CancellationTokenSource? _retry;
    private int _retryIndex;
    private bool _disposed;
    private bool _realtimeLost;
    private bool _refreshAgain;

    /// <summary>
    /// 3c: ochiq bo'limlarning oxirgi to'liq qayta o'qilishi (qayta ulanish / server qaytdi / qayta kirish); testlar kutadi.
    /// </summary>
    public Task Refreshing { get; private set; } = Task.CompletedTask;
    private readonly ClientHome? _home;
    private UiSettings _uiSettings;

    /// <param name="home">ui.json (til, mavzu, oxirgi login) shu yerga; null — saqlanmaydi (snapshot).</param>
    /// <param name="ui">UI oqimiga o'tkazish (testlarda — darhol); null — Avalonia dispatcher.</param>
    public ShellViewModel(IOylikApi api, ServerSettings settings, ClientHome? home = null, TimeProvider? clock = null, Action<Action>? ui = null)
    {
        _api = api;
        Settings = settings;
        _home = home;
        _uiSettings = home is null ? new UiSettings() : UiSettings.Read(home);
        _theme = _uiSettings.Theme;
        _login = _uiSettings.LastLogin ?? "";
        _clock = clock ?? TimeProvider.System;
        _ui = ui ?? (a => Dispatcher.UIThread.Post(a));
        _api.StateChanged += state => _ui(() => OnApiState(state));
        _api.SessionExpired += () => _ui(OnSessionExpired);
        _api.Nudged += nudge => _ui(() => OnNudged(nudge));
        _api.RealtimeChanged += state => _ui(() => OnRealtime(state));
        // B4 (3d): manzil LAN'dan topildi yoki qo'lda o'zgardi (fon oqimidan ham) — matnlar va Sozlamalar yangi manzilni ko'rsatadi
        _api.SettingsChanged += changed => _ui(() => OnServerSettingsChanged(changed));
        AddressEditor = new ServerAddressEditor(api);
        AddressEditor.Changed += () =>
        {
            if (Overlay == ShellOverlay.ServerMissing)
                _ = RetryNowAsync(); // yangi manzil — keyingi urinishni kutmay
        };
        Strings.LanguageChanged += RefreshTexts;
    }

    /// <summary>Joriy server sozlamasi (manzil LAN qidiruvi yoki qo'lda o'zgarsa yangilanadi).</summary>
    public ServerSettings Settings { get; private set; }

    /// <summary>B4 (3d): «Server yo'q» qatlamida — «Mahalliy tarmoqdan qidirish» va «Manzilni o'zgartirish» (kirishsiz).</summary>
    public ServerAddressEditor AddressEditor { get; }

    private void OnServerSettingsChanged(ServerSettings changed)
    {
        Settings = changed;
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(AddressText));
        (_pages.GetValueOrDefault(V2Page.Settings) as SettingsPageViewModel)?.OnServerSettingsChanged(changed);
    }
    public IOylikApi Api => _api;

    public ObservableCollection<NavItem> Nav { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnecting), nameof(IsServerMissing), nameof(IsUpdate), nameof(IsLogin), nameof(IsWorkspaceVisible))]
    private ShellOverlay _overlay = ShellOverlay.Connecting;

    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private V2Page? _currentPageKind;
    /// <summary>Kirgan foydalanuvchi ismi va roli (sidebar pastida, ikki qator).</summary>
    [ObservableProperty] private string _userText = "";
    [ObservableProperty] private string _roleText = "";

    // kirish
    [ObservableProperty] private string _login = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string? _loginError;
    [ObservableProperty] private bool _isBusy;

    // server yo'q
    [ObservableProperty] private string? _missingReason;
    [ObservableProperty] private string _retryText = "";

    // protokol
    [ObservableProperty] private string _protocolText = "";

    public bool IsConnecting => Overlay == ShellOverlay.Connecting;
    public bool IsServerMissing => Overlay == ShellOverlay.ServerMissing;
    public bool IsUpdate => Overlay is ShellOverlay.UpdateApp or ShellOverlay.UpdateServer;
    public bool IsLogin => Overlay == ShellOverlay.Login;

    /// <summary>Ish maydoni ko'rinadimi (qatlam yo'q). Sessiya bo'lsa, qatlam ostida ham u xotirada saqlanadi.</summary>
    public bool IsWorkspaceVisible => Overlay == ShellOverlay.None;

    public string UpdateTitle => Overlay == ShellOverlay.UpdateApp ? Strings.UpdateAppTitle : Strings.UpdateServerTitle;
    public string UpdateHint => Overlay == ShellOverlay.UpdateApp ? Strings.UpdateAppHint : Strings.UpdateServerHint;

    public string AddressText => Strings.ServerMissingAddress(string.Join(" · ", new[] { Settings.LocalUrl, Settings.GlobalUrl }.Where(u => u is not null)));

    /// <summary>Kirgan foydalanuvchi bormi (ish maydoni qurilgan).</summary>
    public bool HasWorkspace => Nav.Count > 0;

    /// <summary>Ishga tushish: server tekshiruvi → kirish (yoki tegishli qatlam).</summary>
    public Task StartAsync() => ConnectAsync();

    private async Task ConnectAsync()
    {
        try
        {
            await _api.CheckAsync();
            StopRetry();
            _retryIndex = 0;
            Overlay = _api.Session is not null ? ShellOverlay.None : ShellOverlay.Login;
        }
        catch (ProtocolMismatchException ex)
        {
            ShowProtocol(ex);
        }
        catch (ServerUnavailableException ex)
        {
            ShowMissing(ex.Message);
        }
    }

    private void ShowProtocol(ProtocolMismatchException ex)
    {
        StopRetry();
        ProtocolText = Strings.ProtocolDetail(ex.ServerProtocol ?? 1, ApiV2.Protocol);
        Overlay = ex.ClientIsOlder ? ShellOverlay.UpdateApp : ShellOverlay.UpdateServer;
        OnPropertyChanged(nameof(UpdateTitle));
        OnPropertyChanged(nameof(UpdateHint));
    }

    /// <summary>«Server yo'q» qatlami va orqa fonda qayta ulanish (ochiq bo'lim saqlanadi).</summary>
    public void ShowMissing(string? reason)
    {
        MissingReason = reason;
        Overlay = ShellOverlay.ServerMissing;
        if (_retry is null)
            _ = RetryLoopAsync();
    }

    private async Task RetryLoopAsync()
    {
        var cts = _retry = new CancellationTokenSource();
        try
        {
            while (!cts.IsCancellationRequested && Overlay == ShellOverlay.ServerMissing)
            {
                var delay = RetryDelays[Math.Min(_retryIndex, RetryDelays.Length - 1)];
                _retryIndex++;
                for (var left = delay; left > 0; left--)
                {
                    RetryText = Strings.ServerRetryIn(left);
                    await Task.Delay(TimeSpan.FromSeconds(1), _clock, cts.Token);
                }
                RetryText = Strings.ServerRetrying;
                await TryReconnectAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_retry, cts))
                _retry = null;
            cts.Dispose();
        }
    }

    private void StopRetry()
    {
        _retry?.Cancel();
        _retry = null;
    }

    [RelayCommand]
    public async Task RetryNowAsync()
    {
        RetryText = Strings.ServerRetrying;
        await TryReconnectAsync();
    }

    private async Task TryReconnectAsync()
    {
        try
        {
            await _api.CheckAsync();
            StopRetry();
            _retryIndex = 0;
            MissingReason = null;
            var wasMissing = Overlay == ShellOverlay.ServerMissing;
            Overlay = _api.Session is not null ? ShellOverlay.None : ShellOverlay.Login;
            if (wasMissing && Overlay == ShellOverlay.None)
                RefreshOpenPages(); // 3c: server yo'q paytidagi o'zgarishlar (sessiyasiz bo'lsa — qayta kirgach, OnSignedIn)
        }
        catch (ProtocolMismatchException ex)
        {
            ShowProtocol(ex);
        }
        catch (ServerUnavailableException ex)
        {
            MissingReason = ex.Message;
        }
    }

    [RelayCommand]
    public async Task SignInAsync()
    {
        if (IsBusy)
            return;
        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrEmpty(Password))
        {
            LoginError = Strings.V2LoginEmpty;
            return;
        }
        IsBusy = true;
        try
        {
            var previous = SignedInUser;
            var session = await _api.LoginAsync(Login, Password);
            Password = "";
            LoginError = null;
            SaveUi(_uiSettings with { LastLogin = session.User.Login });
            OnSignedIn(session, keepWorkspace: previous is { } p && p.Id == session.User.Id);
        }
        catch (InvalidCredentialsException)
        {
            Password = "";
            LoginError = Strings.V2LoginWrong;
        }
        catch (ProtocolMismatchException ex)
        {
            ShowProtocol(ex);
        }
        catch (ServerUnavailableException ex)
        {
            ShowMissing(ex.Message);
        }
        catch (ApiException ex)
        {
            Password = "";
            LoginError = V2Errors.Text(ex); // B4 (1i): ACCOUNT_LOCKED — «N daqiqadan keyin»
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Oxirgi kirgan foydalanuvchi — sessiya tugab, o'sha odam qayta kirsa ish maydoni (ochiq bo'lim) saqlanadi.</summary>
    public UserDto? SignedInUser { get; private set; }

    private void OnSignedIn(UserSession session, bool keepWorkspace)
    {
        SignedInUser = session.User;
        UserText = session.User.Name;
        RoleText = Strings.RoleNameV2(session.User.Role);
        if (!keepWorkspace)
            BuildWorkspace(session.User.Role);
        Overlay = ShellOverlay.None;
        if (keepWorkspace)
            RefreshOpenPages(); // 3c: sessiya tugagan (yoki server yo'q) paytdagi o'zgarishlar
    }

    private void BuildWorkspace(UserRole role)
    {
        DisposePages();
        _firstLoads.Clear();
        Nav.Clear();
        foreach (var page in V2Permissions.PagesFor(role))
            Nav.Add(new NavItem(page));
        OnPropertyChanged(nameof(HasWorkspace));
        Navigate(Nav.First().Page);
    }

    [RelayCommand]
    public void Navigate(V2Page page)
    {
        if (Nav.FirstOrDefault(n => n.Page == page) is not { } item)
            return; // rol ruxsat bermaydi
        foreach (var n in Nav)
            n.IsActive = ReferenceEquals(n, item);
        if (!_pages.TryGetValue(page, out var vm))
            _pages[page] = vm = CreatePage(page);
        else if (vm is SettingsPageViewModel settings && !ReferenceEquals(CurrentPage, vm))
            _ = settings.OnShownAgainAsync(); // 0.3.4: qaytib kelinganda «Kompyuterlar» (holat, yangi ulanganlar) yangilanadi
        CurrentPage = vm;
        CurrentPageKind = page;
    }

    /// <summary>Oylar ekranidan [Ochish]: Oylik ekrani shu oy bilan ochiladi.</summary>
    public void OpenPeriod(Guid periodId)
    {
        Navigate(V2Page.Payroll);
        if (_pages.GetValueOrDefault(V2Page.Payroll) is PayrollPageViewModel payroll)
            _ = payroll.LoadAsync(periodId);
    }

    /// <summary>Bo'limlar tozalanadi; taymerli (Davomat, Bugun) — to'xtatiladi (chiqishdan keyin serverga so'rov ketmasin).</summary>
    private void DisposePages()
    {
        foreach (var p in _pages.Values.OfType<IDisposable>())
            p.Dispose();
        _pages.Clear();
    }

    /// <summary>Dialoglar (oyna egasi — ShellWindow); testlarda soxtasi.</summary>
    public IDialogs? Dialogs { get; set; }

    private object CreatePage(V2Page page)
    {
        switch (page)
        {
            case V2Page.Payroll when SignedInUser is { } user:
                var payroll = new PayrollPageViewModel(_api, user.Role, () => Dialogs, Navigate);
                _firstLoads[page] = payroll.LoadAsync();
                return payroll;
            case V2Page.Employees when SignedInUser is { } user:
                var employees = new EmployeesPageViewModel(_api, user.Role, () => Dialogs);
                _firstLoads[page] = employees.LoadAsync();
                return employees;
            case V2Page.Periods when SignedInUser is { } user:
                var periods = new PeriodsPageViewModel(_api, user.Role, () => Dialogs, OpenPeriod, Navigate);
                _firstLoads[page] = periods.LoadAsync();
                return periods;
            case V2Page.Settings when SignedInUser is { } user:
                var settings = new SettingsPageViewModel(_api, () => Dialogs, this, Settings, user.Id, ui: _ui, clock: _clock);
                _firstLoads[page] = settings.LoadAsync();
                return settings;
            case V2Page.Attendance when SignedInUser is { } user:
                var attendance = new AttendancePageViewModel(_api, user.Role, () => Dialogs);
                _firstLoads[page] = attendance.LoadAsync();
                return attendance;
            case V2Page.Audit when SignedInUser is not null:
                var audit = new AuditPageViewModel(_api);
                _firstLoads[page] = audit.LoadAsync();
                return audit;
            case V2Page.Today when SignedInUser is not null:
                var today = new TodayPanelViewModel(_api);
                _firstLoads[page] = today.LoadAsync();
                return today;
            default:
                return new PlaceholderPage(page);
        }
    }

    /// <summary>Server turtkisi — faqat ochilgan bo'limlar o'zini qayta o'qiydi (qatlam ostidagilar ham).</summary>
    private void OnNudged(SyncNudge nudge)
    {
        if (_disposed || SignedInUser is null)
            return;
        _ = Dispatch(nudge);
    }

    private List<Task> Dispatch(SyncNudge nudge)
    {
        var tasks = new List<Task>();
        if (_pages.GetValueOrDefault(V2Page.Payroll) is PayrollPageViewModel payroll)
            tasks.Add(payroll.OnNudge(nudge));
        if (_pages.GetValueOrDefault(V2Page.Employees) is EmployeesPageViewModel employees)
            tasks.Add(employees.OnNudge(nudge));
        if (_pages.GetValueOrDefault(V2Page.Attendance) is AttendancePageViewModel attendance)
            tasks.Add(attendance.OnNudge(nudge));
        if (_pages.GetValueOrDefault(V2Page.Periods) is PeriodsPageViewModel periods)
            tasks.Add(periods.OnNudge(nudge));
        if (_pages.GetValueOrDefault(V2Page.Settings) is SettingsPageViewModel settings)
            tasks.Add(settings.OnNudge(nudge));
        if (_pages.GetValueOrDefault(V2Page.Today) is TodayPanelViewModel today)
            tasks.Add(today.OnNudge(nudge));
        if (_pages.GetValueOrDefault(V2Page.Audit) is AuditPageViewModel audit)
            tasks.Add(audit.OnNudge(nudge));
        return tasks;
    }

    /// <summary>
    /// 3c: realtime uzilib qayta ulandi (Disconnected → [Connecting →] Connected) — uzilish paytidagi turtkilar yo'qolgan, ochiq
    /// bo'limlar to'liq qayta o'qiladi. Birinchi ulanish (Off/Connecting → Connected) — yo'q: bo'lim endigina yuklangan.
    /// </summary>
    private void OnRealtime(Oylik.Client.Connection.RealtimeState state)
    {
        if (state == Oylik.Client.Connection.RealtimeState.Disconnected)
            _realtimeLost = true;
        else if (state == Oylik.Client.Connection.RealtimeState.Connected && _realtimeLost)
        {
            _realtimeLost = false;
            RefreshOpenPages();
        }
    }

    /// <summary>
    /// 3c: ochiq bo'limlar <see cref="SyncTopic.All"/> turtkisi bilan qayta o'qiladi — joyida (tanlov, tahrirdagi katak, yozilgan,
    /// saqlanmagan qiymat saqlanadi). Yangilash ketayotganda yana so'ralsa — undan keyin bir marta (ko'p emas).
    /// </summary>
    private void RefreshOpenPages()
    {
        if (_disposed || SignedInUser is null || _pages.Count == 0)
            return;
        if (!Refreshing.IsCompleted)
        {
            _refreshAgain = true;
            return;
        }
        Refreshing = RefreshLoopAsync();
    }

    private async Task RefreshLoopAsync()
    {
        do
        {
            _refreshAgain = false;
            await Task.WhenAll(Dispatch(new SyncNudge(SyncTopic.All)));
        }
        while (_refreshAgain && !_disposed && SignedInUser is not null);
    }

    [RelayCommand]
    public async Task SignOutAsync()
    {
        await _api.LogoutAsync();
        SignedInUser = null;
        UserText = "";
        RoleText = "";
        DisposePages();
        _firstLoads.Clear();
        Nav.Clear();
        CurrentPage = null;
        CurrentPageKind = null;
        OnPropertyChanged(nameof(HasWorkspace));
        Password = "";
        LoginError = null;
        Overlay = ShellOverlay.Login;
    }

    // ---------- Til va mavzu (ui.json) ----------

    /// <summary>App mavzuni qo'llaydi (Avalonia ThemeVariant).</summary>
    public Action<Oylik.Core.Domain.UiTheme>? ApplyTheme { get; set; }

    [ObservableProperty] private Oylik.Core.Domain.UiTheme _theme;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeToggleTip))]
    private bool _isDarkActual;

    public string ThemeToggleTip => IsDarkActual ? Strings.ThemeToLight : Strings.ThemeToDark;

    public IReadOnlyList<string> LanguageShortOptions => Strings.LanguageShortNames;

    public int LanguageIndex
    {
        get => (int)Strings.Language;
        set
        {
            if (value < 0 || value == (int)Strings.Language)
                return;
            Strings.SetLanguage((UiLanguage)value);
            SaveUi(_uiSettings with { Language = UiLanguages.Code((UiLanguage)value) });
        }
    }

    [RelayCommand]
    private void ToggleTheme() => SetTheme(IsDarkActual ? Oylik.Core.Domain.UiTheme.Light : Oylik.Core.Domain.UiTheme.Dark);

    /// <summary>Sozlamalar → Ko'rinish (Yorug' / Qorong'i / Tizim) va yon paneldagi tugma — ui.json ga yoziladi.</summary>
    public void SetTheme(Oylik.Core.Domain.UiTheme theme)
    {
        Theme = theme;
        ApplyTheme?.Invoke(Theme);
        SaveUi(_uiSettings with { Theme = Theme });
    }

    private void SaveUi(UiSettings settings)
    {
        _uiSettings = settings;
        if (_home is null)
            return;
        try
        {
            settings.Write(_home);
        }
        catch (IOException)
        {
            // afzallik — ma'lumot emas; yozilmasa ham ish davom etadi
        }
    }

    private void OnApiState(ApiState state)
    {
        if (_disposed)
            return;
        if (state == ApiState.Unavailable && Overlay is ShellOverlay.None or ShellOverlay.Login)
            ShowMissing(MissingReason);
    }

    private void OnSessionExpired()
    {
        if (_disposed)
            return;
        Password = "";
        LoginError = Strings.V2SessionExpired;
        if (Overlay == ShellOverlay.None)
            Overlay = ShellOverlay.Login;
    }

    private void RefreshTexts()
    {
        foreach (var n in Nav)
            n.RefreshTexts();
        foreach (var p in _pages.Values.OfType<PlaceholderPage>())
            p.RefreshTexts();
        foreach (var p in _pages.Values.OfType<PayrollPageViewModel>())
            p.RefreshTexts();
        foreach (var p in _pages.Values.OfType<EmployeesPageViewModel>())
            p.RefreshTexts();
        foreach (var p in _pages.Values.OfType<AttendancePageViewModel>())
            p.RefreshTexts();
        foreach (var p in _pages.Values.OfType<TodayPanelViewModel>())
            p.Build();
        foreach (var p in _pages.Values.OfType<PeriodsPageViewModel>())
            p.RefreshTexts();
        foreach (var p in _pages.Values.OfType<SettingsPageViewModel>())
            p.RefreshTexts();
        foreach (var p in _pages.Values.OfType<AuditPageViewModel>())
            p.RefreshTexts();
        if (SignedInUser is { } u)
            RoleText = Strings.RoleNameV2(u.Role);
        OnPropertyChanged(nameof(UpdateTitle));
        OnPropertyChanged(nameof(UpdateHint));
        OnPropertyChanged(nameof(AddressText));
        OnPropertyChanged(nameof(LanguageIndex));
        OnPropertyChanged(nameof(ThemeToggleTip));
        if (LoginError is not null)
            LoginError = null; // eski til matni — keyingi urinishda yangisi
    }

    public void Dispose()
    {
        _disposed = true;
        StopRetry();
        Strings.LanguageChanged -= RefreshTexts;
    }
}
