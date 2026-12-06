using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Agent.Resources;
using Serilog;

namespace Oylik.Agent;

/// <summary>
/// Tray «Sozlamalar…» oynasi — desktop shart emas. Ikki varaq: Server (faqat mavjud o'rnatmaga ulanish — JOIN; manzillar) va
/// Terminallar (Bosqich 8 §6: ro'yxat — nom, manzil, rejim, yoqiq, holat; Qo'shish / Tahrirlash / O'chirish, muharrirda Tekshirish /
/// Saqlash; «Dastlabki import: N kun»). Hamma sozlama agent.json ga yoziladi (parollar — agent.secrets), fayl qo'lda tahrirlansa
/// oyna qayta ochilganda yangisini ko'rsatadi; fayl xato bo'lsa yuqorida banner (qator + sabab).
/// Mantiq — <see cref="AgentSettingsModel"/> (UI'siz, testlanadi); bu oyna faqat maydonlar va matnlar. Har saqlashdan keyin
/// <paramref name="saved"/> chaqiriladi — worker darhol tick qiladi.
/// §0: Server varag'ida «Bu o'rnatmada xodim yo'q — Kompyuter ID to'g'rimi?» ogohlantirishi + «Davom et».
/// Ekran: oyna ish maydonidan (taskbar'siz, DPI hisobga olingan) baland bo'lmaydi — maydonlar scroll ichida, tugmalar va natija
/// xabari pastdagi doimiy panelda; yuklangach ish maydoni markazida (1366×768 da ham «Ulanish» ko'rinadi).
/// </summary>
public sealed class SettingsWindow : Window
{
    private const string PasswordPlaceholder = "********";

    private readonly AgentSettingsModel _model;
    private readonly Action _saved;
    private readonly AgentLanguage? _language;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Umumiy: agent.json xatosi banneri va fayl yo'li
    private readonly TextBlock _configError = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold, IsVisible = false, Foreground = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)) };

    // Server
    private readonly TextBlock _serverState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _localUrl = new() { Watermark = "http://192.168.1.10:5000" };
    private readonly TextBox _globalUrl = new() { Watermark = "https://oylik.example.uz" };
    private readonly TextBox _mainId = new() { Watermark = "00000000-0000-0000-0000-000000000000" };
    private readonly TextBox _code = new() { MaxLength = 6, Watermark = "123456" };
    private readonly Button _join = new() { HorizontalAlignment = HorizontalAlignment.Left };
    /// <summary>JOIN'siz manzil to'g'rilash — faqat ulangan agentda yoqiq.</summary>
    private readonly Button _saveUrls = new() { IsEnabled = false };
    private readonly TextBlock _serverMessage = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    /// <summary>§0.2: xodimsiz o'rnatma ogohlantirishi va «Davom et» — faqat <see cref="AgentSettingsSnapshot.NeedsImportConfirmation"/> da.</summary>
    private readonly TextBlock _emptyWarning = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold, IsVisible = false };
    private readonly Button _continueImport = new() { IsVisible = false };

    // Terminallar: ro'yxat + muharrir
    private readonly StackPanel _terminalList = new() { Spacing = 6 };
    private readonly TextBlock _terminalsEmpty = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 };
    private readonly StackPanel _editor = new() { Spacing = 8, IsVisible = false };
    private readonly TextBlock _editorTitle = new() { FontWeight = FontWeight.SemiBold };
    private readonly TextBox _terminalName = new() { MaxLength = AgentConfig.MaxNameLength, Watermark = "Asosiy" };
    private readonly TextBox _terminalUrl = new() { Watermark = "192.168.1.2" };
    private readonly TextBox _terminalPassword = new() { PasswordChar = '•' };
    private readonly ComboBox _terminalMode = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _terminalEnabled = new() { IsChecked = true };
    /// <summary>Tahrirlanayotgan terminal kaliti; null — yangi.</summary>
    private string? _editingKey;
    private bool _editingHasPassword;
    /// <summary>§0.3: «Dastlabki import: N kun» (0–90) — o'zgarganda darhol saqlanadi.</summary>
    private readonly NumericUpDown _lookBack = new()
    {
        Minimum = 0, Maximum = AgentState.MaxInitialLookBackDays, Increment = 1, FormatString = "0", ClipValueToMinMax = true,
        Value = AgentState.DefaultInitialLookBackDays, Width = 140, HorizontalAlignment = HorizontalAlignment.Left,
    };
    private bool _applying;
    private readonly Button _add = new();
    private readonly Button _test = new();
    private readonly Button _save = new();
    private readonly Button _cancel = new();
    private readonly TextBlock _terminalMessage = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

    private readonly Button _close = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
    private readonly StackPanel _body = new() { Spacing = 14 };
    private readonly TextBlock _loading = new() { Opacity = 0.7 };

    // Pastki doimiy panel: varaqqa qarab tugmalar + natija xabari (scroll faqat maydonlar ustida)
    private readonly StackPanel _serverActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _terminalActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Border _footer = new() { IsVisible = false };
    private bool _placed;

    /// <summary>Ekran chetidan bo'sh joy (har tomonda), DIP — oyna balandligi ish maydonidan 2× shuncha kam.</summary>
    public const double ScreenMargin = 20;

    /// <summary>Test/snapshot: monitor o'rniga shu ish maydoni (DIP) — kichik ekranni simulyatsiya qilish.</summary>
    public Rect? WorkingAreaOverride { get; set; }

    /// <param name="language">Snapshot uchun: bazadagi til o'rniga shu til. null — bazadagi (desktop tanlagan) til.</param>
    /// <param name="model">Testlar uchun: soxta terminal bilan model; null — haqiqiy.</param>
    public SettingsWindow(AgentStore store, Action saved, AgentLanguage? language = null, AgentSettingsModel? model = null)
    {
        _saved = saved;
        _language = language;
        _model = model ?? new AgentSettingsModel(store, log: m => Log.Information("{Message}", m));
        Title = AgentStrings.AgentSettingsTitle;
        Width = 560;
        MinWidth = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;

        _join.Click += async (_, _) => await GuardAsync(JoinAsync);
        _saveUrls.Click += async (_, _) => await GuardAsync(SaveServerUrlsAsync);
        _continueImport.Click += async (_, _) => await GuardAsync(ConfirmImportAsync);
        _add.Click += (_, _) => OpenEditor(null);
        _test.Click += async (_, _) => await GuardAsync(TestTerminalAsync);
        _save.Click += async (_, _) => await GuardAsync(SaveTerminalAsync);
        _cancel.Click += (_, _) => CloseEditor();
        _lookBack.ValueChanged += async (_, _) => { if (!_applying) await GuardAsync(SaveLookBackAsync); };
        _close.Click += (_, _) => Close();
        Opened += async (_, _) => await GuardAsync(LoadAsync);

        _loading.Text = AgentStrings.AgentSettingsLoading;
        _body.Children.Add(_loading);
        _serverActions.Children.Add(_join);
        _serverActions.Children.Add(_saveUrls);
        _serverActions.Children.Add(_continueImport);
        _terminalActions.Children.Add(_add);
        _terminalActions.Children.Add(_test);
        _terminalActions.Children.Add(_save);
        _terminalActions.Children.Add(_cancel);
        var actions = new DockPanel();
        DockPanel.SetDock(_close, Dock.Right);
        actions.Children.Add(_close);
        actions.Children.Add(new StackPanel { Spacing = 8, Children = { _serverActions, _terminalActions } });
        _footer.Padding = new Thickness(16, 10, 16, 12);
        _footer.BorderThickness = new Thickness(0, 1, 0, 0);
        _footer.BorderBrush = new SolidColorBrush(Color.FromArgb(48, 128, 128, 128));
        _footer.Child = new StackPanel { Spacing = 8, Children = { actions, _serverMessage, _terminalMessage } };
        DockPanel.SetDock(_footer, Dock.Bottom);
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new Border { Padding = new Thickness(16, 10, 16, 14), Child = _body },
        };
        Content = new DockPanel { Children = { _footer, scroll } };
        Opened += (_, _) => FitToScreen();
        SizeChanged += (_, _) =>
        {
            if (_placed)
                KeepInside(); // varaq almashganda balandlik o'zgaradi — oyna ish maydonidan chiqmasin
        };
    }

    /// <summary>Oyna turgan monitorning ish maydoni (taskbar'siz) — DIP'da; test/snapshot'da <see cref="WorkingAreaOverride"/>.</summary>
    private Rect? WorkingArea()
    {
        if (WorkingAreaOverride is { } fixedArea)
            return fixedArea;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
            return null;
        var s = screen.Scaling;
        var wa = screen.WorkingArea;
        return new Rect(wa.X / s, wa.Y / s, wa.Width / s, wa.Height / s);
    }

    /// <summary>Balandlik/kenglik chegarasi — ish maydonidan oshmaydi (balandlik kontentdan, sig'masa maydonlar scroll bo'ladi).</summary>
    private void FitToScreen()
    {
        if (WorkingArea() is not { } area)
            return;
        MaxHeight = Math.Max(240, area.Height - 2 * ScreenMargin);
        MaxWidth = Math.Max(320, area.Width - 2 * ScreenMargin);
        if (Width > MaxWidth)
            Width = MaxWidth;
    }

    private double PositionScaling => WorkingAreaOverride is null ? DesktopScaling : 1;

    /// <summary>Yuklangach (haqiqiy balandlik ma'lum) — ish maydoni markaziga; keyin faqat ichida ushlab turiladi.</summary>
    private void CenterInWorkingArea()
    {
        if (WorkingArea() is not { } area)
            return;
        var frame = FrameSize ?? ClientSize;
        var s = PositionScaling;
        var x = area.X + Math.Max(0, (area.Width - frame.Width) / 2);
        var y = area.Y + Math.Max(0, (area.Height - frame.Height) / 2);
        Position = new PixelPoint((int)Math.Round(x * s), (int)Math.Round(y * s));
        _placed = true;
    }

    /// <summary>Oyna ish maydonidan chiqib ketgan bo'lsa — ichiga suriladi.</summary>
    private void KeepInside()
    {
        if (WorkingArea() is not { } area)
            return;
        var frame = FrameSize ?? ClientSize;
        var s = PositionScaling;
        var x = Math.Clamp(Position.X / s, area.X, Math.Max(area.X, area.Right - frame.Width));
        var y = Math.Clamp(Position.Y / s, area.Y, Math.Max(area.Y, area.Bottom - frame.Height));
        var target = new PixelPoint((int)Math.Round(x * s), (int)Math.Round(y * s));
        if (target != Position)
            Position = target;
    }

    private static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 };

    private static StackPanel Field(string label, Control input) => new()
    {
        Spacing = 3,
        Children = { new TextBlock { Text = label, FontSize = 12 }, input },
    };

    private static TabItem Section(string tab, string title, params Control[] children)
    {
        var panel = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap } },
        };
        foreach (var c in children)
            panel.Children.Add(c);
        return new TabItem { Header = tab, Content = panel, FontSize = 14 };
    }

    /// <summary>Ikki varaq: «Server» va «Terminallar»; yuqorida agent.json xatosi banneri; pastda tugmalar paneli.</summary>
    private void BuildLayout()
    {
        _body.Children.Clear();
        _join.Content = AgentStrings.JoinButton;
        _saveUrls.Content = AgentStrings.SaveServerAddresses;
        _continueImport.Content = AgentStrings.AgentContinueImport;
        _emptyWarning.Text = AgentStrings.AgentNoEmployeesWarning;
        _add.Content = AgentStrings.AgentTerminalAdd;
        _test.Content = AgentStrings.TerminalTest;
        _save.Content = AgentStrings.TerminalSave;
        _cancel.Content = AgentStrings.AgentTerminalCancel;
        _close.Content = AgentStrings.AgentStatusClose;
        _terminalsEmpty.Text = AgentStrings.AgentTerminalsEmpty;
        _terminalEnabled.Content = new TextBlock { Text = AgentStrings.TerminalEnabledLabel, TextWrapping = TextWrapping.Wrap };
        _terminalMode.ItemsSource = TerminalModes.All.Select(m => AgentStrings.AgentTerminalModeName(m)).ToList();
        if (_terminalMode.SelectedIndex < 0)
            _terminalMode.SelectedIndex = 0;

        _editor.Children.Clear();
        foreach (var c in new Control[]
                 {
                     _editorTitle,
                     Field(AgentStrings.AgentTerminalNameLabel, _terminalName),
                     Field(AgentStrings.TerminalUrlLabel, _terminalUrl),
                     Field(AgentStrings.TerminalPasswordLabel, _terminalPassword),
                     Hint(AgentStrings.AgentTerminalPasswordKept),
                     Field(AgentStrings.AgentTerminalModeLabel, _terminalMode),
                     _terminalEnabled,
                 })
            _editor.Children.Add(c);

        var tabs = new TabControl();
        tabs.Items.Add(Section(AgentStrings.AgentTabServer, AgentStrings.AgentSettingsServerSection,
            Hint(AgentStrings.AgentSettingsServerHint),
            _serverState,
            _emptyWarning,
            Field(AgentStrings.LocalServerUrl, _localUrl),
            Field(AgentStrings.GlobalServerUrl, _globalUrl),
            Field(AgentStrings.JoinInstallationIdLabel, _mainId),
            Field(AgentStrings.JoinCodeLabel, _code),
            Hint(AgentStrings.AgentJoinCodeHint),
            Hint(AgentStrings.AgentServerUrlsHint)));
        tabs.Items.Add(Section(AgentStrings.AgentTabTerminal, AgentStrings.AgentTerminalsSection,
            Hint(AgentStrings.AgentTerminalsHint),
            _terminalList,
            _terminalsEmpty,
            _editor,
            Field(AgentStrings.AgentInitialLookBackLabel, _lookBack),
            Hint(AgentStrings.AgentInitialLookBackHint),
            Hint(AgentStrings.AgentConfigFileHint(_model.Store.ConfigFile.Path))));
        // Server ulangan bo'lsa odatda terminal sozlanadi — o'sha varaq ochiq.
        tabs.SelectedIndex = _model.Current is { ServerConfigured: true, ApiKeyUnreadable: false } ? 1 : 0;
        tabs.SelectionChanged += (_, _) => ShowActionsFor(tabs.SelectedIndex);
        ShowActionsFor(tabs.SelectedIndex);

        _body.Children.Add(_configError);
        _body.Children.Add(tabs);
        _footer.IsVisible = true;
    }

    /// <summary>Pastki panelda faqat ochiq varaqning tugmalari va xabari.</summary>
    private void ShowActionsFor(int tab)
    {
        _serverActions.IsVisible = _serverMessage.IsVisible = tab == 0;
        _terminalActions.IsVisible = _terminalMessage.IsVisible = tab == 1;
    }

    /// <summary>Terminal varag'i tugmalari: ro'yxat rejimida «Qo'shish», muharrirda «Tekshirish / Saqlash / Bekor».</summary>
    private void ShowTerminalButtons()
    {
        var editing = _editor.IsVisible;
        _add.IsVisible = !editing;
        _test.IsVisible = _save.IsVisible = editing;
        _cancel.IsVisible = editing && (_terminalList.Children.Count > 0 || _editingKey is not null);
    }

    /// <summary>Baza o'qilib maydonlar to'ldirildi (yoki xato chiqdi) — snapshot shuni kutadi.</summary>
    public Task SettingsLoaded => _loaded.Task;

    /// <summary>Snapshot/test uchun: 0 — Server, 1 — Terminallar varag'i.</summary>
    public void SelectTab(int index)
    {
        if (_body.Children.OfType<TabControl>().FirstOrDefault() is { } tabs)
            tabs.SelectedIndex = index;
    }

    /// <summary>Test uchun: muharrirni ochish (null — yangi terminal).</summary>
    public void OpenEditor(string? key)
    {
        var item = key is null ? null : _model.Current?.TerminalList.FirstOrDefault(t => t.Config.Key == key);
        _editingKey = item?.Config.Key;
        _editingHasPassword = item?.HasPassword ?? false;
        _editorTitle.Text = item is null ? AgentStrings.AgentTerminalNewTitle : AgentStrings.AgentTerminalEditTitle(item.Config.Name);
        _terminalName.Text = item?.Config.Name ?? "";
        _terminalUrl.Text = item?.Config.Url ?? "";
        _terminalPassword.Text = _editingHasPassword ? PasswordPlaceholder : "";
        _terminalMode.SelectedIndex = TerminalModes.All.ToList().IndexOf(item?.Config.Mode ?? TerminalMode.Button);
        _terminalEnabled.IsChecked = item?.Config.Enabled ?? true;
        _editor.IsVisible = true;
        _terminalMessage.Text = "";
        ShowTerminalButtons();
    }

    private void CloseEditor()
    {
        _editingKey = null;
        _editor.IsVisible = false;
        ShowTerminalButtons();
    }

    private async Task LoadAsync()
    {
        try
        {
            var s = await _model.LoadAsync();
            AgentStrings.SetLanguage(_language ?? AgentLanguages.Parse(s.Language));
            BuildLayout();
            Title = AgentStrings.AgentSettingsTitle;
            Apply(s);
            // SizeToContent yangi balandlikni layout'dan keyin beradi — markazlash o'shanda.
            Dispatcher.UIThread.Post(CenterInWorkingArea, DispatcherPriority.Loaded);
        }
        finally
        {
            _loaded.TrySetResult();
        }
    }

    /// <summary>Holatni maydonlarga (parol ko'rsatilmaydi — faqat «bor» belgisi); terminallar ro'yxati qayta chiziladi.</summary>
    private void Apply(AgentSettingsSnapshot s)
    {
        _applying = true;
        try
        {
            _configError.Text = s.ConfigError is { } err ? AgentStrings.AgentConfigError(err) : "";
            _configError.IsVisible = s.ConfigError is not null;
            _localUrl.Text = s.LocalServerUrl ?? "";
            _globalUrl.Text = s.GlobalServerUrl ?? "";
            _serverState.Text = s.ApiKeyUnreadable ? AgentStrings.AgentApiKeyUnreadable
                : s.ServerConfigured ? AgentStrings.AgentServerJoined(s.InstallationId.ToString())
                : AgentStrings.AgentServerNotJoined;
            _saveUrls.IsEnabled = s.ServerConfigured; // hali JOIN qilinmagan — avval ulanish
            _emptyWarning.IsVisible = _continueImport.IsVisible = s.NeedsImportConfirmation;
            _lookBack.Value = s.InitialLookBackDays;
            RenderTerminals(s);
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>Ro'yxat: har qatorda nom · rejim · holat (faol / kutilmoqda / o'chiq), manzil · seriya, Tahrirlash / O'chirish.</summary>
    private void RenderTerminals(AgentSettingsSnapshot s)
    {
        _terminalList.Children.Clear();
        var items = s.TerminalList;
        var activeKey = items.FirstOrDefault(t => t.Config.Enabled)?.Config.Key;
        foreach (var item in items)
        {
            var t = item.Config;
            var state = !t.Enabled ? AgentStrings.AgentTerminalStateOff : t.Key == activeKey ? AgentStrings.AgentTerminalStateActive : AgentStrings.AgentTerminalStateWaiting;
            var head = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold, Text = $"{t.Name} · {AgentStrings.AgentTerminalModeShort(t.Mode)} · {state}" };
            var detail = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75,
                Text = string.Join(" · ", new[] { t.Url, t.Serial.Length > 0 ? t.Serial : AgentStrings.AgentTerminalSerialUnknown, item.HasPassword ? null : AgentStrings.AgentTerminalNoPassword }.Where(x => x is not null)),
            };
            var edit = new Button { Content = AgentStrings.AgentTerminalEdit, FontSize = 12, Tag = t.Key };
            var delete = new Button { Content = AgentStrings.AgentTerminalDelete, FontSize = 12, Tag = t.Key };
            edit.Click += (_, _) => OpenEditor(t.Key);
            delete.Click += async (_, _) => await GuardAsync(() => DeleteTerminalAsync(t));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top, Children = { edit, delete } };
            DockPanel.SetDock(buttons, Dock.Right);
            _terminalList.Children.Add(new Border
            {
                Padding = new Thickness(10, 8),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128)),
                Child = new DockPanel { Children = { buttons, new StackPanel { Spacing = 2, Children = { head, detail } } } },
            });
        }
        _terminalsEmpty.IsVisible = items.Count == 0;
        if (items.Count == 0 && !_editor.IsVisible)
            OpenEditor(null); // birinchi terminal — muharrir darhol ochiq («Saqlash» ko'rinadi)
        else if (_editingKey is not null && items.All(t => t.Config.Key != _editingKey))
            CloseEditor(); // tahrirlanayotgan terminal faylda o'chirilgan
        ShowTerminalButtons();
    }

    /// <summary>Parol maydoni o'zgarmagan (yulduzchalar) yoki bo'sh — null: model saqlanganini ishlatadi.</summary>
    private string? EnteredPassword()
    {
        var text = _terminalPassword.Text ?? "";
        return text.Length == 0 || text == PasswordPlaceholder ? null : text;
    }

    /// <summary>§0.3: maydon qiymati (bo'sh — standart 30).</summary>
    private int EnteredLookBackDays() => (int)Math.Round((double)(_lookBack.Value ?? AgentState.DefaultInitialLookBackDays));

    private TerminalConfig Draft()
    {
        var existing = _editingKey is null ? null : _model.Current?.TerminalList.FirstOrDefault(t => t.Config.Key == _editingKey)?.Config;
        return (existing ?? new TerminalConfig()) with
        {
            Name = _terminalName.Text?.Trim() ?? "",
            Url = _terminalUrl.Text?.Trim() ?? "",
            Mode = TerminalModes.All[Math.Max(0, _terminalMode.SelectedIndex)],
            Enabled = _terminalEnabled.IsChecked == true,
        };
    }

    /// <summary>§0.2: «Davom et» — xodimsiz o'rnatmada ham terminaldan import boshlansin.</summary>
    private async Task ConfirmImportAsync()
    {
        SetBusy(true);
        try
        {
            await _model.ConfirmImportAsync();
            _serverMessage.Text = AgentStrings.AgentImportContinued;
            if (_model.Current is { } s)
                Apply(s);
            _saved();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task JoinAsync()
    {
        _serverMessage.Text = AgentStrings.AgentJoining;
        SetBusy(true);
        try
        {
            var r = await _model.JoinAsync(_localUrl.Text, _globalUrl.Text, _mainId.Text, _code.Text);
            if (r.Outcome == AgentJoinOutcome.DifferentServer && await ConfirmAsync(AgentStrings.AgentSwitchServerConfirm))
                r = await _model.JoinAsync(_localUrl.Text, _globalUrl.Text, _mainId.Text, _code.Text, switchConfirmed: true);
            _serverMessage.Text = r.Outcome switch
            {
                AgentJoinOutcome.Joined => $"{AgentStrings.JoinedInstallation(r.TabelBase)} {AgentStrings.AgentSettingsSaved}{FoundSuffix(r.FoundLocalUrl)}",
                AgentJoinOutcome.TwoServers => AgentStrings.AgentTwoServers,
                AgentJoinOutcome.DifferentServer => AgentStrings.AgentServerNotJoined, // tasdiq rad etildi — hech narsa o'zgarmadi
                AgentJoinOutcome.ServerIdMissing => AgentStrings.AgentServerIdMissing,
                AgentJoinOutcome.UrlRequired => AgentStrings.ServerUrlRequired,
                AgentJoinOutcome.UrlInvalid => AgentStrings.ServerUrlInvalid,
                AgentJoinOutcome.InstallationIdInvalid => AgentStrings.JoinInstallationIdInvalid,
                AgentJoinOutcome.CodeRequired => AgentStrings.JoinCodeRequired,
                AgentJoinOutcome.CodeWrong => AgentStrings.JoinCodeWrong,
                AgentJoinOutcome.CodeUsed => AgentStrings.JoinCodeUsed,
                AgentJoinOutcome.CodeExpired => AgentStrings.JoinCodeExpired,
                AgentJoinOutcome.TooManyAttempts => AgentStrings.JoinTooManyAttempts,
                _ => AgentStrings.ServerUnreachable(r.Error ?? ""),
            };
            if (r.Ok)
            {
                _code.Text = "";
                _mainId.Text = "";
                if (_model.Current is { } s)
                    Apply(s);
                _saved();
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Manzil o'zgardi (IP/domen), kalit o'sha — JOIN'siz saqlash.</summary>
    private async Task SaveServerUrlsAsync()
    {
        _serverMessage.Text = AgentStrings.AgentServerUrlsChecking;
        SetBusy(true);
        try
        {
            var r = await _model.SaveServerUrlsAsync(_localUrl.Text, _globalUrl.Text);
            if (r.Outcome == AgentUrlsOutcome.DifferentServer)
            {
                if (!await ConfirmAsync(AgentStrings.AgentSwitchServerConfirm))
                {
                    _serverMessage.Text = AgentStrings.AgentServerUrlsSavedNot;
                    return;
                }
                await _model.SwitchServerAsync(r.ServerId, _localUrl.Text, _globalUrl.Text);
                _serverMessage.Text = AgentStrings.AgentServerSwitched;
                if (_model.Current is { } sw)
                    Apply(sw);
                _saved();
                return;
            }
            _serverMessage.Text = r.Outcome switch
            {
                AgentUrlsOutcome.Saved => AgentStrings.AgentServerUrlsSaved + FoundSuffix(r.FoundLocalUrl),
                AgentUrlsOutcome.TwoServers => AgentStrings.AgentTwoServers,
                AgentUrlsOutcome.ServerIdMissing => AgentStrings.AgentServerIdMissing,
                AgentUrlsOutcome.NotJoined => AgentStrings.AgentServerUrlsNotJoined,
                AgentUrlsOutcome.KeyUnreadable => AgentStrings.AgentApiKeyUnreadable,
                AgentUrlsOutcome.UrlRequired => AgentStrings.ServerUrlRequired,
                AgentUrlsOutcome.UrlInvalid => AgentStrings.ServerUrlInvalid,
                _ => AgentStrings.ServerUnreachable(r.Error ?? ""),
            };
            if (r.Ok)
            {
                if (_model.Current is { } s)
                    Apply(s);
                _saved();
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static string FoundSuffix(string? foundLocalUrl) => foundLocalUrl is null ? "" : " " + AgentStrings.AgentLocalUrlFound(foundLocalUrl);

    /// <summary>Tasdiq oynasi — STANDART tugma «Yo'q» (Enter/Esc = rad etish): server almashishi, terminalni o'chirish.</summary>
    private async Task<bool> ConfirmAsync(string text)
    {
        var yes = new Button { Content = AgentStrings.Yes, MinWidth = 90 };
        var no = new Button { Content = AgentStrings.No, MinWidth = 90, IsDefault = true, IsCancel = true };
        var dialog = new Window
        {
            Title = AgentStrings.AgentSettingsTitle,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border
            {
                Padding = new Thickness(16),
                Child = new StackPanel
                {
                    Spacing = 14,
                    Children =
                    {
                        new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } },
                    },
                },
            },
        };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        dialog.Opened += (_, _) => no.Focus();
        return await dialog.ShowDialog<bool?>(this) == true;
    }

    private async Task TestTerminalAsync()
    {
        _terminalMessage.Text = AgentStrings.AgentTerminalBusy;
        SetBusy(true);
        try
        {
            var r = await _model.TestTerminalAsync(_terminalUrl.Text, EnteredPassword());
            _terminalMessage.Text = TerminalText(r, ok: AgentStrings.TerminalTestOk(r.Info?.Model ?? "", r.Info?.Firmware ?? ""));
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Muharrirdagi terminal → agent.json (yangi yoki tahrir); parol → agent.secrets.</summary>
    private async Task SaveTerminalAsync()
    {
        _terminalMessage.Text = AgentStrings.AgentTerminalBusy;
        SetBusy(true);
        try
        {
            var r = await _model.SaveTerminalAsync(Draft(), EnteredPassword(), replaceKey: _editingKey, initialLookBackDays: EnteredLookBackDays());
            _terminalMessage.Text = TerminalText(r, ok: $"{AgentStrings.TerminalSaved} {AgentStrings.AgentSettingsSaved}");
            if (r.Ok)
            {
                CloseEditor();
                if (_model.Current is { } s)
                    Apply(s);
                _saved();
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task DeleteTerminalAsync(TerminalConfig t)
    {
        if (!await ConfirmAsync(AgentStrings.AgentTerminalDeleteConfirm(t.Name)))
            return;
        SetBusy(true);
        try
        {
            await _model.RemoveTerminalAsync(t.Key);
            if (_editingKey == t.Key)
                CloseEditor();
            _terminalMessage.Text = AgentStrings.AgentTerminalRemoved;
            if (_model.Current is { } s)
                Apply(s);
            _saved();
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>§0.3: maydon o'zgardi — darhol saqlanadi (terminal saqlashini kutmaydi).</summary>
    private async Task SaveLookBackAsync()
    {
        if (!await _model.SaveInitialLookBackDaysAsync(EnteredLookBackDays()))
        {
            _terminalMessage.Text = AgentStrings.AgentInitialLookBackInvalid;
            return;
        }
        _saved();
    }

    private static string TerminalText(AgentTerminalResult r, string ok) => r.Outcome switch
    {
        AgentTerminalOutcome.Ok => ok,
        AgentTerminalOutcome.UrlRequired => AgentStrings.TerminalUrlRequired,
        AgentTerminalOutcome.PasswordRequired => AgentStrings.TerminalPasswordRequired,
        AgentTerminalOutcome.LookBackInvalid => AgentStrings.AgentInitialLookBackInvalid,
        AgentTerminalOutcome.ConfigInvalid => AgentStrings.AgentConfigError(r.Error ?? ""),
        _ => r.Error ?? "",
    };

    private void SetBusy(bool busy)
    {
        _join.IsEnabled = !busy;
        _saveUrls.IsEnabled = !busy && _model.Current is { ServerConfigured: true };
        _continueImport.IsEnabled = !busy;
        _add.IsEnabled = _test.IsEnabled = _save.IsEnabled = _cancel.IsEnabled = !busy;
        foreach (var b in _terminalList.Children.OfType<Border>().Select(x => x.Child).OfType<DockPanel>().SelectMany(d => d.Children.OfType<StackPanel>()).SelectMany(p => p.Children.OfType<Button>()))
            b.IsEnabled = !busy;
    }

    /// <summary>UI hodisasidagi kutilmagan xato oynani/agentni yiqitmasin — logga va xabar qatoriga.</summary>
    private async Task GuardAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Sozlamalar oynasi xatosi");
            var text = AgentStrings.AgentLastError(ex.Message);
            if (_body.Children.Contains(_loading))
                _loading.Text = text;
            else
                (_serverMessage.IsVisible ? _serverMessage : _terminalMessage).Text = text;
            SetBusy(false);
        }
    }
}
