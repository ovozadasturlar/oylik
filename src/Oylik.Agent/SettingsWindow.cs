using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Oylik.Agent.Resources;
using Oylik.Contracts;
using Oylik.Data;
using Oylik.Data.Agent;
using Serilog;

namespace Oylik.Agent;

/// <summary>
/// Bosqich 8 §6: agent «Sozlamalar» oynasi — desktop uslubida (Semi + AppStyles): chapda bo'limlar, o'ngda mazmun, pastda bo'lim tugmalari.
/// Bo'limlar: Server (manzillar, ulanish, Kompyuter ID/kod, xodimsiz o'rnatma «Davom et»), Terminallar (kartalar, qo'shish/tahrirlash,
/// Tekshirish, «Dastlabki import»), Terminal amallari (Yuz olish — xodim tanlab, Xodimlarni qayta yozish, Tozalash — tasdiq; buyruq
/// agent.db navbatiga, sikl bajaradi — alohida xizmat jarayonida ham), Jurnal (agent.json xatosi, oxirgi buyruqlar, log fayli), Til.
/// Mantiq — <see cref="AgentSettingsModel"/>; bu oyna faqat maydonlar va matnlar. Har saqlashdan keyin <paramref name="saved"/> — worker
/// darhol tick qiladi. Ekran: oyna ish maydonidan baland bo'lmaydi, yuklangach markazda; <c>--snapshot</c> har bo'limni 3 tilda PNG qiladi.
/// </summary>
public sealed class SettingsWindow : Window
{
    private const string PasswordPlaceholder = "********";
    public const int ServerSection = 0, TerminalsSection = 1, ActionsSection = 2, JournalSection = 3, LanguageSection = 4;
    /// <summary>Snapshot fayl nomlari — bo'lim tartibida.</summary>
    public static readonly string[] SectionNames = ["server", "terminals", "actions", "journal", "language"];
    private static readonly TimeSpan CommandWait = TimeSpan.FromSeconds(120);

    private readonly AgentSettingsModel _model;
    private readonly Action _saved;
    private readonly AgentLanguage? _language;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _closing = new();

    // Chap panel + mazmun
    private readonly StackPanel _nav = new() { Spacing = 2 };
    private readonly Button[] _navButtons = new Button[SectionNames.Length];
    private readonly Control?[] _sections = new Control?[SectionNames.Length];
    private readonly StackPanel[] _footers = new StackPanel[SectionNames.Length];
    private readonly TextBlock[] _messages = new TextBlock[SectionNames.Length];
    private readonly ContentControl _content = new();
    private readonly Border _footer = new();
    private readonly TextBlock _loading = new() { Opacity = 0.7 };
    private readonly Button _close = new();
    private int _section;

    // Server
    private readonly TextBlock _serverState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _emptyWarning = new() { IsVisible = false };
    private readonly TextBlock _emptyWarningText = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly TextBox _localUrl = new() { Watermark = "http://192.168.1.10:5000" };
    private readonly TextBox _globalUrl = new() { Watermark = "https://oylik.example.uz" };
    private readonly TextBox _mainId = new() { Watermark = "00000000-0000-0000-0000-000000000000" };
    private readonly TextBox _code = new() { MaxLength = 6, Watermark = "123456" };
    private readonly Button _join = new();
    private readonly Button _saveUrls = new() { IsEnabled = false };
    private readonly Button _continueImport = new() { IsVisible = false };

    // Terminallar
    private readonly StackPanel _terminalList = new() { Spacing = 8 };
    private readonly TextBlock _terminalsEmpty = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _editor = new() { IsVisible = false };
    private readonly TextBlock _editorTitle = new() { FontWeight = FontWeight.SemiBold, FontSize = 15 };
    private readonly TextBox _terminalName = new() { MaxLength = AgentConfig.MaxNameLength, Watermark = "Asosiy" };
    private readonly TextBox _terminalUrl = new() { Watermark = "192.168.1.2" };
    private readonly TextBox _terminalPassword = new() { PasswordChar = '•' };
    private readonly ComboBox _terminalMode = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _terminalEnabled = new() { IsChecked = true };
    private readonly NumericUpDown _lookBack = new()
    {
        Minimum = 0, Maximum = AgentConfig.MaxInitialLookBackDays, Increment = 1, FormatString = "0", ClipValueToMinMax = true,
        Value = AgentConfig.DefaultInitialLookBackDays, Width = 140, HorizontalAlignment = HorizontalAlignment.Left,
    };
    private string? _editingKey;
    private bool _editingHasPassword;
    private bool _applying;
    private readonly Button _add = new();
    private readonly Button _test = new();
    private readonly Button _save = new();
    private readonly Button _cancel = new();

    // Terminal amallari
    private readonly ComboBox _employee = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private IReadOnlyList<AgentEmployee> _employees = [];
    /// <summary>Bosqich 8: buyruq qaysi terminalga (yoqilganlar ro'yxati; bittasi bo'lsa tanlovsiz).</summary>
    private readonly ComboBox _actionTerminal = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private IReadOnlyList<TerminalConfig> _actionTerminals = [];
    private readonly TextBlock _actionsTerminal = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _capture = new();
    private readonly Button _pushAll = new();
    private readonly Button _wipe = new();
    private readonly Button _fixClock = new();
    private readonly Image _captured = new() { MaxWidth = 160, MaxHeight = 200, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = false };
    private readonly StackPanel _recentCommands = new() { Spacing = 4 };

    // Jurnal
    private readonly Border _configError = new() { IsVisible = false };
    private readonly TextBlock _configErrorText = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly StackPanel _journalCommands = new() { Spacing = 4 };
    private readonly StackPanel _logLines = new() { Spacing = 2 };
    private readonly Button _refreshJournal = new();
    private readonly Button _openLogs = new();

    // Til
    private readonly RadioButton[] _languages = AgentLanguages.All.Select(_ => new RadioButton { GroupName = "agent-lang" }).ToArray();

    private bool _placed;

    /// <summary>Ekran chetidan bo'sh joy (har tomonda), DIP — oyna balandligi ish maydonidan 2× shuncha kam.</summary>
    public const double ScreenMargin = 20;

    /// <summary>Test/snapshot: monitor o'rniga shu ish maydoni (DIP) — kichik ekranni simulyatsiya qilish.</summary>
    public Rect? WorkingAreaOverride { get; set; }

    /// <param name="language">Snapshot uchun: bazadagi til o'rniga shu til. null — bazadagi til.</param>
    /// <param name="model">Testlar uchun: soxta terminal bilan model; null — haqiqiy.</param>
    public SettingsWindow(AgentStore store, Action saved, AgentLanguage? language = null, AgentSettingsModel? model = null)
    {
        _saved = saved;
        _language = language;
        _model = model ?? new AgentSettingsModel(store, log: m => Log.Information("{Message}", m));
        Title = AgentStrings.AgentSettingsTitle;
        Width = 860;
        Height = 600;
        MinWidth = 680;
        MinHeight = 420;
        CanResize = true;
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
        _capture.Click += async (_, _) => await GuardAsync(CaptureFaceAsync);
        _pushAll.Click += async (_, _) => await GuardAsync(() => RunActionAsync(TerminalCommandType.PushAll, null));
        _wipe.Click += async (_, _) => await GuardAsync(WipeAsync);
        _fixClock.Click += async (_, _) => await GuardAsync(FixClockAsync);
        _refreshJournal.Click += async (_, _) => await GuardAsync(RefreshJournalAsync);
        _openLogs.Click += (_, _) => OpenLogs();
        for (var i = 0; i < _languages.Length; i++)
        {
            var lang = AgentLanguages.All[i];
            var button = _languages[i];
            button.IsCheckedChanged += async (_, _) => { if (!_applying && button.IsChecked == true) await GuardAsync(() => ChangeLanguageAsync(lang)); };
        }
        _close.Click += (_, _) => Close();
        Closed += (_, _) => _closing.Cancel();
        Opened += async (_, _) => await GuardAsync(LoadAsync);

        _loading.Text = AgentStrings.AgentSettingsLoading;
        _content.Content = new Border { Padding = new Thickness(24), Child = _loading };
        for (var i = 0; i < SectionNames.Length; i++)
        {
            _footers[i] = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
            _messages[i] = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };
        }
        _footers[ServerSection].Children.AddRange([_join, _saveUrls, _continueImport]);
        _footers[TerminalsSection].Children.AddRange([_add, _test, _save, _cancel]);
        _footers[JournalSection].Children.AddRange([_refreshJournal, _openLogs]);

        var footerActions = new StackPanel { Spacing = 8 };
        foreach (var f in _footers)
            footerActions.Children.Add(f);
        var footerMessages = new StackPanel();
        foreach (var m in _messages)
            footerMessages.Children.Add(m);
        _footer.Padding = new Thickness(24, 12);
        _footer.BorderThickness = new Thickness(0, 1, 0, 0);
        _footer.BorderBrush = new SolidColorBrush(Color.FromArgb(48, 128, 128, 128));
        _footer.Child = new StackPanel { Spacing = 8, Children = { footerActions, footerMessages } };
        _footer.IsVisible = false;

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _content,
        };
        var right = new DockPanel();
        DockPanel.SetDock(_footer, Avalonia.Controls.Dock.Bottom);
        right.Children.Add(_footer);
        right.Children.Add(scroll);

        DockPanel.SetDock(_close, Avalonia.Controls.Dock.Bottom);
        var sidebar = new Border
        {
            Width = 224,
            Padding = new Thickness(12, 16),
            BorderThickness = new Thickness(0, 0, 1, 0),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 128, 128, 128)),
            Child = new DockPanel
            {
                Children =
                {
                    _close,
                    new StackPanel
                    {
                        Spacing = 14,
                        Children =
                        {
                            new TextBlock { Text = AgentStrings.AgentTrayTitle, FontWeight = FontWeight.Bold, FontSize = 16, Margin = new Thickness(12, 0, 0, 4) },
                            _nav,
                        },
                    },
                },
            },
        };
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Grid.SetColumn(right, 1);
        root.Children.Add(sidebar);
        root.Children.Add(right);
        Content = root;
        Opened += (_, _) => FitToScreen();
        SizeChanged += (_, _) =>
        {
            if (_placed)
                KeepInside();
        };
    }

    // ---------- ekran ----------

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

    /// <summary>Oyna ish maydonidan oshmaydi: baland/keng bo'lsa qisqartiriladi (mazmun scroll ichida).</summary>
    private void FitToScreen()
    {
        if (WorkingArea() is not { } area)
            return;
        MaxHeight = Math.Max(240, area.Height - 2 * ScreenMargin);
        MaxWidth = Math.Max(320, area.Width - 2 * ScreenMargin);
        if (Height > MaxHeight)
            Height = MaxHeight;
        if (Width > MaxWidth)
            Width = MaxWidth;
    }

    private double PositionScaling => WorkingAreaOverride is null ? DesktopScaling : 1;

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

    // ---------- yordamchilar (uslub: AppStyles klasslari) ----------

    private static TextBlock Muted(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        t.Classes.Add("muted");
        return t;
    }

    private static TextBlock H1(string text)
    {
        var t = new TextBlock { Text = text };
        t.Classes.Add("h1");
        return t;
    }

    private static Border Card(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 10 };
        foreach (var c in children)
            panel.Children.Add(c);
        var b = new Border { Padding = new Thickness(20, 16), Child = panel };
        b.Classes.Add("card");
        return b;
    }

    private static StackPanel Field(string label, Control input)
    {
        var l = new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        l.Classes.Add("muted");
        return new StackPanel { Spacing = 4, Children = { l, input } };
    }

    private static StackPanel Section(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 16, Margin = new Thickness(24, 20, 24, 24), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var c in children)
            panel.Children.Add(c);
        return panel;
    }

    private void Primary(Button button)
    {
        if (!button.Classes.Contains("Primary"))
            button.Classes.Add("Primary");
        if (this.TryFindResource("SolidButton", out var theme) && theme is ControlTheme t)
            button.Theme = t;
    }

    private static Border Badge(string text, bool ok)
    {
        var b = new Border { Child = new TextBlock { Text = text, FontSize = 12 } };
        b.Classes.Add("badge");
        b.Classes.Add(ok ? "open" : "closed");
        return b;
    }

    // ---------- layout ----------

    /// <summary>Barcha bo'limlar quriladi (til almashganda qayta); tanlangan bo'lim <see cref="SelectTab"/> bilan ko'rsatiladi.</summary>
    private void BuildLayout()
    {
        // Qayta qurishda doimiy maydonlar (TextBox, Button…) eski panellardan ajratiladi — Avalonia bitta controlni ikki joyga qo'ymaydi.
        _content.Content = null;
        foreach (var section in _sections)
            DetachAll(section);
        Title = AgentStrings.AgentSettingsTitle;
        _close.Content = AgentStrings.AgentStatusClose;
        _join.Content = AgentStrings.JoinButton;
        Primary(_join);
        _saveUrls.Content = AgentStrings.SaveServerAddresses;
        _continueImport.Content = AgentStrings.AgentContinueImport;
        _emptyWarningText.Text = AgentStrings.AgentNoEmployeesWarning;
        _add.Content = AgentStrings.AgentTerminalAdd;
        Primary(_add);
        _test.Content = AgentStrings.TerminalTest;
        _save.Content = AgentStrings.TerminalSave;
        Primary(_save);
        _cancel.Content = AgentStrings.AgentTerminalCancel;
        _terminalsEmpty.Text = AgentStrings.AgentTerminalsEmpty;
        if (!_terminalsEmpty.Classes.Contains("muted"))
            _terminalsEmpty.Classes.Add("muted");
        _terminalEnabled.Content = new TextBlock { Text = AgentStrings.TerminalEnabledLabel, TextWrapping = TextWrapping.Wrap };
        var modeIndex = _terminalMode.SelectedIndex;
        _terminalMode.ItemsSource = TerminalModes.All.Select(AgentStrings.AgentTerminalModeName).ToList();
        _terminalMode.SelectedIndex = Math.Max(0, modeIndex);
        _capture.Content = AgentStrings.AgentActionCapture;
        Primary(_capture);
        _pushAll.Content = AgentStrings.AgentActionPushAll;
        _wipe.Content = AgentStrings.AgentActionWipe;
        if (!_wipe.Classes.Contains("Danger"))
            _wipe.Classes.Add("Danger");
        _fixClock.Content = AgentStrings.AgentActionFixClock;
        _refreshJournal.Content = AgentStrings.AgentJournalRefresh;
        _openLogs.Content = AgentStrings.AgentJournalOpenFolder;
        _configErrorText.Foreground = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));
        _emptyWarning.Child ??= _emptyWarningText;
        if (!_emptyWarning.Classes.Contains("warn"))
            _emptyWarning.Classes.Add("warn");
        _configError.Child ??= _configErrorText;
        if (!_configError.Classes.Contains("warn"))
            _configError.Classes.Add("warn");
        if (!_editor.Classes.Contains("card"))
            _editor.Classes.Add("card");
        _editor.Padding = new Thickness(20, 16);

        // Server
        _sections[ServerSection] = Section(
            H1(AgentStrings.AgentTabServer),
            Card(new TextBlock { Text = AgentStrings.AgentSettingsServerSection, FontWeight = FontWeight.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap },
                Muted(AgentStrings.AgentSettingsServerHint), _serverState),
            _emptyWarning,
            Card(Field(AgentStrings.LocalServerUrl, _localUrl), Field(AgentStrings.GlobalServerUrl, _globalUrl), Muted(AgentStrings.AgentServerUrlsHint)),
            Card(Field(AgentStrings.JoinInstallationIdLabel, _mainId), Field(AgentStrings.JoinCodeLabel, _code), Muted(AgentStrings.AgentJoinCodeHint)));

        // Terminallar
        _editor.Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                _editorTitle,
                Field(AgentStrings.AgentTerminalNameLabel, _terminalName),
                Field(AgentStrings.TerminalUrlLabel, _terminalUrl),
                Field(AgentStrings.TerminalPasswordLabel, _terminalPassword),
                Muted(AgentStrings.AgentTerminalPasswordKept),
                Field(AgentStrings.AgentTerminalModeLabel, _terminalMode),
                _terminalEnabled,
            },
        };
        _sections[TerminalsSection] = Section(
            H1(AgentStrings.AgentTerminalsSection),
            Muted(AgentStrings.AgentTerminalsHint),
            _terminalList,
            _terminalsEmpty,
            _editor,
            Card(Field(AgentStrings.AgentInitialLookBackLabel, _lookBack), Muted(AgentStrings.AgentInitialLookBackHint)),
            Muted(AgentStrings.AgentConfigFileHint(_model.Store.ConfigFile.Path)));

        // Terminal amallari
        _sections[ActionsSection] = Section(
            H1(AgentStrings.AgentNavActions),
            Muted(AgentStrings.AgentActionsHint),
            _actionsTerminal,
            Card(Field(AgentStrings.AgentTabTerminal, _actionTerminal), Field(AgentStrings.AgentActionEmployee, _employee), _capture, Muted(AgentStrings.AgentActionCaptureHint), _captured),
            Card(_pushAll, Muted(AgentStrings.AgentActionPushAllHint)),
            Card(_wipe, Muted(AgentStrings.AgentActionWipeHint)),
            Card(_fixClock, Muted(AgentStrings.AgentActionFixClockHint)),
            Card(new TextBlock { Text = AgentStrings.AgentJournalCommands, FontWeight = FontWeight.SemiBold }, _recentCommands));

        // Jurnal
        _sections[JournalSection] = Section(
            H1(AgentStrings.AgentNavJournal),
            Muted(AgentStrings.AgentJournalHint),
            _configError,
            Card(new TextBlock { Text = AgentStrings.AgentJournalCommands, FontWeight = FontWeight.SemiBold }, _journalCommands),
            Card(new TextBlock { Text = AgentStrings.AgentJournalLog, FontWeight = FontWeight.SemiBold }, _logLines));

        // Til
        var segments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        for (var i = 0; i < _languages.Length; i++)
        {
            _languages[i].Content = AgentStrings.AgentLanguageName(AgentLanguages.All[i]);
            if (!_languages[i].Classes.Contains("segment"))
                _languages[i].Classes.Add("segment");
            segments.Children.Add(_languages[i]);
        }
        var segmented = new Border { Child = segments };
        segmented.Classes.Add("segmented");
        _sections[LanguageSection] = Section(H1(AgentStrings.AgentNavLanguage), Card(Muted(AgentStrings.AgentLanguageHint), segmented));

        // Navigatsiya
        _nav.Children.Clear();
        string[] titles = [AgentStrings.AgentTabServer, AgentStrings.AgentTerminalsSection, AgentStrings.AgentNavActions, AgentStrings.AgentNavJournal, AgentStrings.AgentNavLanguage];
        for (var i = 0; i < titles.Length; i++)
        {
            var index = i;
            var b = new Button { Content = new TextBlock { Text = titles[i], TextWrapping = TextWrapping.Wrap }, HorizontalContentAlignment = HorizontalAlignment.Left };
            b.Classes.Add("nav");
            b.Click += (_, _) => SelectTab(index);
            _navButtons[i] = b;
            _nav.Children.Add(b);
        }
        _footer.IsVisible = true;
        SelectTab(_section);
    }

    /// <summary>Konteynerlarni (Panel/Border) bo'shatadi — ichidagi doimiy controllar yangi panelga qo'yilishi mumkin bo'lsin.</summary>
    private static void DetachAll(Control? root)
    {
        switch (root)
        {
            case Panel panel:
                var children = panel.Children.ToList();
                panel.Children.Clear();
                foreach (var child in children)
                    DetachAll(child);
                break;
            case Border border:
                var inner = border.Child;
                border.Child = null;
                DetachAll(inner);
                break;
        }
    }

    /// <summary>Bo'limni ko'rsatish (snapshot/test ham): 0 Server, 1 Terminallar, 2 Terminal amallari, 3 Jurnal, 4 Til.</summary>
    public void SelectTab(int index)
    {
        _section = Math.Clamp(index, 0, SectionNames.Length - 1);
        if (_sections[0] is null)
            return; // hali yuklanmagan — BuildLayout o'zi ko'rsatadi
        _content.Content = _sections[_section];
        for (var i = 0; i < SectionNames.Length; i++)
        {
            _navButtons[i]?.Classes.Set("active", i == _section);
            _footers[i].IsVisible = i == _section && _footers[i].Children.Count > 0;
            _messages[i].IsVisible = i == _section;
        }
        UpdateFooter();
        if (_section == TerminalsSection)
            ShowTerminalButtons();
        if (_section is ActionsSection or JournalSection)
            _ = GuardAsync(RefreshJournalAsync);
    }

    private void ShowTerminalButtons()
    {
        var editing = _editor.IsVisible;
        _add.IsVisible = !editing;
        _test.IsVisible = _save.IsVisible = editing;
        _cancel.IsVisible = editing && (_terminalList.Children.Count > 0 || _editingKey is not null);
    }

    private TextBlock Message => _messages[_section];

    /// <summary>Pastki panel faqat tugmasi yoki xabari bor bo'limda ko'rinadi (Til/Amallar — xabar bo'lsa).</summary>
    private void UpdateFooter() =>
        _footer.IsVisible = _sections[0] is not null && (_footers[_section].Children.Count > 0 || !string.IsNullOrEmpty(_messages[_section].Text));

    private void Say(string text, int? section = null)
    {
        _messages[section ?? _section].Text = text;
        UpdateFooter();
    }

    /// <summary>Baza o'qilib maydonlar to'ldirildi (yoki xato chiqdi) — snapshot shuni kutadi.</summary>
    public Task SettingsLoaded => _loaded.Task;

    /// <summary>Terminal muharririni ochish (null — yangi).</summary>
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
        Say("", TerminalsSection);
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
            Apply(s);
            await RefreshEmployeesAsync();
            Dispatcher.UIThread.Post(CenterInWorkingArea, DispatcherPriority.Loaded);
        }
        finally
        {
            _loaded.TrySetResult();
        }
    }

    /// <summary>Holatni maydonlarga (parol ko'rsatilmaydi); terminallar ro'yxati qayta chiziladi.</summary>
    private void Apply(AgentSettingsSnapshot s)
    {
        _applying = true;
        try
        {
            _configErrorText.Text = s.ConfigError is { } err ? AgentStrings.AgentConfigError(err) : "";
            _configError.IsVisible = s.ConfigError is not null;
            _localUrl.Text = s.LocalServerUrl ?? "";
            _globalUrl.Text = s.GlobalServerUrl ?? "";
            _serverState.Text = s.ApiKeyUnreadable ? AgentStrings.AgentApiKeyUnreadable
                : s.ServerConfigured ? AgentStrings.AgentServerJoined(s.InstallationId.ToString())
                : AgentStrings.AgentServerNotJoined;
            _saveUrls.IsEnabled = s.ServerConfigured;
            _emptyWarning.IsVisible = _continueImport.IsVisible = s.NeedsImportConfirmation;
            _lookBack.Value = s.InitialLookBackDays;
            var current = _language ?? AgentLanguages.Parse(s.Language);
            for (var i = 0; i < _languages.Length; i++)
                _languages[i].IsChecked = AgentLanguages.All[i] == current;
            RenderTerminals(s);
            _actionTerminals = s.TerminalList.Where(t => t.Config.Enabled).Select(t => t.Config).ToList();
            _actionTerminal.ItemsSource = _actionTerminals.Select(t => $"{t.Name} · {t.Url}").ToList();
            _actionTerminal.SelectedIndex = _actionTerminals.Count == 0 ? -1 : Math.Clamp(_actionTerminal.SelectedIndex, 0, _actionTerminals.Count - 1);
            _actionTerminal.IsVisible = _actionTerminals.Count > 1;
            _actionsTerminal.Text = _actionTerminals.Count == 0 ? AgentStrings.AgentActionNoTerminal
                : _actionTerminals.Count == 1 ? $"{AgentStrings.AgentTabTerminal}: {_actionTerminals[0].Name} · {_actionTerminals[0].Url}" : "";
            _actionsTerminal.IsVisible = _actionTerminals.Count <= 1;
            _capture.IsEnabled = _pushAll.IsEnabled = _wipe.IsEnabled = _fixClock.IsEnabled = _actionTerminals.Count > 0;
        }
        finally
        {
            _applying = false;
        }
    }

    private void RenderTerminals(AgentSettingsSnapshot s)
    {
        _terminalList.Children.Clear();
        var items = s.TerminalList;
        var activeKey = items.FirstOrDefault(t => t.Config.Enabled)?.Config.Key;
        foreach (var item in items)
        {
            var t = item.Config;
            var state = !t.Enabled ? AgentStrings.AgentTerminalStateOff : t.Key == activeKey ? AgentStrings.AgentTerminalStateActive : AgentStrings.AgentTerminalStateWaiting;
            var head = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10,
                Children =
                {
                    new TextBlock { Text = t.Name, FontWeight = FontWeight.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center },
                    Badge(state, t.Enabled && t.Key == activeKey),
                },
            };
            var detail = Muted(string.Join(" · ", new[]
            {
                AgentStrings.AgentTerminalModeShort(t.Mode), t.Url,
                t.Serial.Length > 0 ? t.Serial : AgentStrings.AgentTerminalSerialUnknown,
                item.HasPassword ? null : AgentStrings.AgentTerminalNoPassword,
            }.Where(x => x is not null)));
            var edit = new Button { Content = AgentStrings.AgentTerminalEdit, FontSize = 12 };
            var delete = new Button { Content = AgentStrings.AgentTerminalDelete, FontSize = 12 };
            edit.Click += (_, _) => OpenEditor(t.Key);
            delete.Click += async (_, _) => await GuardAsync(() => DeleteTerminalAsync(t));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top, Children = { edit, delete } };
            DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
            var card = new Border { Padding = new Thickness(16, 12), Child = new DockPanel { Children = { buttons, new StackPanel { Spacing = 4, Children = { head, detail } } } } };
            card.Classes.Add("card");
            _terminalList.Children.Add(card);
        }
        _terminalsEmpty.IsVisible = items.Count == 0;
        if (items.Count == 0 && !_editor.IsVisible)
            OpenEditor(null);
        else if (_editingKey is not null && items.All(t => t.Config.Key != _editingKey))
            CloseEditor();
        ShowTerminalButtons();
    }

    private async Task RefreshEmployeesAsync()
    {
        _employees = await _model.ListEmployeesAsync(_closing.Token);
        var selected = _employee.SelectedIndex;
        _employee.ItemsSource = _employees.Select(e => $"{e.FullName} · {e.TabelNo}").ToList();
        _employee.SelectedIndex = _employees.Count == 0 ? -1 : Math.Clamp(selected, 0, _employees.Count - 1);
        _employee.PlaceholderText = _employees.Count == 0 ? AgentStrings.AgentActionNoEmployees : null;
    }

    private async Task RefreshJournalAsync()
    {
        var commands = await _model.RecentCommandsAsync(20, _closing.Token);
        foreach (var panel in new[] { _recentCommands, _journalCommands })
        {
            panel.Children.Clear();
            foreach (var c in commands.Take(panel == _recentCommands ? 6 : 20))
            {
                var state = c.FinishedAt is null ? AgentStrings.AgentCommandPending : c.Done ? AgentStrings.AgentCommandDone : AgentStrings.AgentCommandFailed;
                var who = c.EmployeeId is { } id ? _employees.FirstOrDefault(e => e.Id == id)?.FullName : null;
                var text = $"{c.ReceivedAt.ToLocalTime():dd.MM HH:mm} · {AgentStrings.AgentCommandName(c.Type)}{(who is null ? "" : " · " + who)} · {state}{(c.Error is null ? "" : " — " + c.Error)}";
                var line = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                if (c.FinishedAt is not null && !c.Done)
                    line.Foreground = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));
                panel.Children.Add(line);
            }
            if (commands.Count == 0)
                panel.Children.Add(Muted(AgentStrings.AgentJournalEmpty));
        }
        _logLines.Children.Clear();
        var lines = _model.ReadLogTail(40);
        foreach (var l in lines)
            _logLines.Children.Add(new TextBlock { Text = l, TextWrapping = TextWrapping.Wrap, FontSize = 11, FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace") });
        if (lines.Count == 0)
            _logLines.Children.Add(Muted(AgentStrings.AgentJournalEmpty));
    }

    private string? EnteredPassword()
    {
        var text = _terminalPassword.Text ?? "";
        return text.Length == 0 || text == PasswordPlaceholder ? null : text;
    }

    private int EnteredLookBackDays() => (int)Math.Round((double)(_lookBack.Value ?? AgentConfig.DefaultInitialLookBackDays));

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

    // ---------- Server ----------

    private async Task ConfirmImportAsync()
    {
        SetBusy(true);
        try
        {
            await _model.ConfirmImportAsync();
            Say(AgentStrings.AgentImportContinued);
            Reapply();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task JoinAsync()
    {
        Say(AgentStrings.AgentJoining);
        SetBusy(true);
        try
        {
            var r = await _model.JoinAsync(_localUrl.Text, _globalUrl.Text, _mainId.Text, _code.Text);
            if (r.Outcome == AgentJoinOutcome.DifferentServer && await ConfirmAsync(AgentStrings.AgentSwitchServerConfirm))
                r = await _model.JoinAsync(_localUrl.Text, _globalUrl.Text, _mainId.Text, _code.Text, switchConfirmed: true);
            if (r.Outcome == AgentJoinOutcome.NeedsConfirmation)
            {
                // B4 (G3): tekshiruv natijasi (boshqa o'rnatmaga o'tish ogohlantirishi, mos kelmaganlar) — standart javob «Yo'q».
                if (!await ConfirmAsync($"{JoinCheckText(r.Check!)}\n\n{AgentStrings.AgentJoinCheckConfirm}"))
                {
                    _model.CancelJoin();
                    Say(AgentStrings.AgentJoinCancelled);
                    return;
                }
                r = await _model.ConfirmJoinAsync();
            }
            Say(r.Outcome switch
            {
                AgentJoinOutcome.KindMismatch => AgentStrings.AgentJoinKindMismatch,
                AgentJoinOutcome.TargetEmpty => $"{AgentStrings.AgentJoinBlockedEmpty}\n{JoinCheckText(r.Check!)}",
                AgentJoinOutcome.Joined => $"{AgentStrings.JoinedInstallation(r.TabelBase)} {AgentStrings.AgentSettingsSaved}{FoundSuffix(r.FoundLocalUrl)}",
                AgentJoinOutcome.TwoServers => AgentStrings.AgentTwoServers,
                AgentJoinOutcome.DifferentServer => AgentStrings.AgentServerNotJoined,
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
            });
            if (r.Ok)
            {
                _code.Text = "";
                _mainId.Text = "";
                Reapply();
                await RefreshEmployeesAsync();
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task SaveServerUrlsAsync()
    {
        Say(AgentStrings.AgentServerUrlsChecking);
        SetBusy(true);
        try
        {
            var r = await _model.SaveServerUrlsAsync(_localUrl.Text, _globalUrl.Text);
            if (r.Outcome == AgentUrlsOutcome.DifferentServer)
            {
                if (!await ConfirmAsync(AgentStrings.AgentSwitchServerConfirm))
                {
                    Say(AgentStrings.AgentServerUrlsSavedNot);
                    return;
                }
                await _model.SwitchServerAsync(r.ServerId, _localUrl.Text, _globalUrl.Text);
                Say(AgentStrings.AgentServerSwitched);
                Reapply();
                return;
            }
            Say(r.Outcome switch
            {
                AgentUrlsOutcome.Saved => AgentStrings.AgentServerUrlsSaved + FoundSuffix(r.FoundLocalUrl),
                AgentUrlsOutcome.TwoServers => AgentStrings.AgentTwoServers,
                AgentUrlsOutcome.ServerIdMissing => AgentStrings.AgentServerIdMissing,
                AgentUrlsOutcome.NotJoined => AgentStrings.AgentServerUrlsNotJoined,
                AgentUrlsOutcome.KeyUnreadable => AgentStrings.AgentApiKeyUnreadable,
                AgentUrlsOutcome.UrlRequired => AgentStrings.ServerUrlRequired,
                AgentUrlsOutcome.UrlInvalid => AgentStrings.ServerUrlInvalid,
                _ => AgentStrings.ServerUnreachable(r.Error ?? ""),
            });
            if (r.Ok)
                Reapply();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static string FoundSuffix(string? foundLocalUrl) => foundLocalUrl is null ? "" : " " + AgentStrings.AgentLocalUrlFound(foundLocalUrl);

    /// <summary>B4 (G3): ulanishdan oldingi tekshiruv matni (tasdiq oynasi / to'xtatish xabari); mos kelmaganlar 10 tagacha.</summary>
    public static string JoinCheckText(AgentJoinCheck check)
    {
        const int Shown = 10;
        var lines = new List<string>();
        if (check.SwitchingInstallation)
            lines.Add(AgentStrings.AgentSwitchInstallationWarning);
        lines.Add(AgentStrings.AgentJoinCheckEmployees(check.Employees));
        if (check.Mismatches.Count > 0)
        {
            lines.Add(AgentStrings.AgentJoinCheckMismatches(check.Mismatches.Count));
            lines.AddRange(check.Mismatches.Take(Shown).Select(m => "• " + (m.ServerName is null
                ? AgentStrings.AgentJoinCheckTabelMissing(m.TabelNo, m.TerminalName)
                : AgentStrings.AgentJoinCheckNameDiffers(m.TabelNo, m.TerminalName, m.ServerName))));
            if (check.Mismatches.Count > Shown)
                lines.Add(AgentStrings.AgentJoinCheckMore(check.Mismatches.Count - Shown));
        }
        else if (check.TerminalUsers > 0)
            lines.Add(AgentStrings.AgentJoinCheckAllMatch);
        lines.AddRange(check.Unchecked.Select(u => AgentStrings.AgentJoinCheckUnchecked(u.Terminal, u.Error)));
        return string.Join("\n", lines);
    }

    /// <summary>Tasdiq oynasi — STANDART tugma «Yo'q» (Enter/Esc = rad etish).</summary>
    private async Task<bool> ConfirmAsync(string text)
    {
        var yes = new Button { Content = AgentStrings.Yes, MinWidth = 90 };
        Primary(yes);
        var no = new Button { Content = AgentStrings.No, MinWidth = 90, IsDefault = true, IsCancel = true };
        var dialog = new Window
        {
            Title = AgentStrings.AgentSettingsTitle,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border
            {
                Padding = new Thickness(20),
                Child = new StackPanel
                {
                    Spacing = 16,
                    Children =
                    {
                        new ScrollViewer { MaxHeight = 420, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } }, // B4: uzun tekshiruv ro'yxati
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

    // ---------- Terminallar ----------

    private async Task TestTerminalAsync()
    {
        Say(AgentStrings.AgentTerminalBusy);
        SetBusy(true);
        try
        {
            var r = await _model.TestTerminalAsync(_terminalUrl.Text, EnteredPassword());
            Say(TerminalText(r, ok: AgentStrings.TerminalTestOk(r.Info?.Model ?? "", r.Info?.Firmware ?? "")));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task SaveTerminalAsync()
    {
        Say(AgentStrings.AgentTerminalBusy);
        SetBusy(true);
        try
        {
            var r = await _model.SaveTerminalAsync(Draft(), EnteredPassword(), replaceKey: _editingKey, initialLookBackDays: EnteredLookBackDays());
            Say(TerminalText(r, ok: $"{AgentStrings.TerminalSaved} {AgentStrings.AgentSettingsSaved}"));
            if (r.Ok)
            {
                CloseEditor();
                Reapply();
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
            Say(AgentStrings.AgentTerminalRemoved);
            Reapply();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task SaveLookBackAsync()
    {
        if (!await _model.SaveInitialLookBackDaysAsync(EnteredLookBackDays()))
        {
            Say(AgentStrings.AgentInitialLookBackInvalid, TerminalsSection);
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

    // ---------- Terminal amallari ----------

    private async Task CaptureFaceAsync()
    {
        if (_employee.SelectedIndex < 0 || _employee.SelectedIndex >= _employees.Count)
        {
            Say(AgentStrings.AgentActionNoEmployees);
            return;
        }
        await RunActionAsync(TerminalCommandType.CaptureFace, _employees[_employee.SelectedIndex].Id);
    }

    /// <summary>§2.7: terminal soatiga agent vaqti — to'g'ridan terminalga (oyna jarayonidan), natija xabar va jurnalda.</summary>
    private async Task FixClockAsync()
    {
        Say(AgentStrings.AgentActionClockBusy);
        SetBusy(true);
        try
        {
            var key = _actionTerminal.SelectedIndex >= 0 && _actionTerminal.SelectedIndex < _actionTerminals.Count ? _actionTerminals[_actionTerminal.SelectedIndex].Key : null;
            var r = await _model.FixClockAsync(key, _closing.Token);
            Say(r.Outcome switch
            {
                AgentTerminalOutcome.Ok => AgentStrings.AgentActionClockFixed(r.DriftBefore ?? 0, r.DriftAfter ?? 0),
                AgentTerminalOutcome.UrlRequired => AgentStrings.AgentActionNoTerminal,
                AgentTerminalOutcome.PasswordRequired => AgentStrings.TerminalPasswordRequired,
                _ => AgentStrings.AgentActionFailed(r.Error ?? ""),
            });
            _saved();
            await RefreshJournalAsync();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task WipeAsync()
    {
        if (!await ConfirmAsync(AgentStrings.AgentActionWipeConfirm))
            return;
        await RunActionAsync(TerminalCommandType.WipeUsers, null);
    }

    /// <summary>Buyruq navbatga → sikl bajaradi (shu yoki xizmat jarayoni) → natija bazadan kuzatiladi (120 s).</summary>
    private async Task RunActionAsync(TerminalCommandType type, Guid? employeeId)
    {
        _captured.IsVisible = false;
        Say(AgentStrings.AgentActionQueued);
        SetBusy(true);
        try
        {
            var key = _actionTerminal.SelectedIndex >= 0 && _actionTerminal.SelectedIndex < _actionTerminals.Count ? _actionTerminals[_actionTerminal.SelectedIndex].Key : null;
            var id = await _model.EnqueueCommandAsync(type, employeeId, _closing.Token, key);
            _saved();
            var started = DateTimeOffset.UtcNow;
            AgentCommandLog? result = null;
            while (DateTimeOffset.UtcNow - started < CommandWait && !_closing.IsCancellationRequested)
            {
                result = await _model.GetCommandAsync(id, _closing.Token);
                if (result?.FinishedAt is not null)
                    break;
                await Task.Delay(700, _closing.Token);
            }
            if (result?.FinishedAt is null)
                Say(AgentStrings.AgentActionTimeout);
            else if (result.Done)
            {
                Say(AgentStrings.AgentActionDone);
                if (result.ResultBase64 is { Length: > 0 } jpeg)
                    ShowCaptured(jpeg);
            }
            else
                Say(AgentStrings.AgentActionFailed(result.Error ?? ""));
            await RefreshJournalAsync();
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ShowCaptured(string base64)
    {
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(base64));
            _captured.Source = new Bitmap(stream);
            _captured.IsVisible = true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IOException)
        {
            Log.Warning(ex, "Olingan yuz rasmi ko'rsatilmadi");
        }
    }

    // ---------- Jurnal / Til ----------

    private void OpenLogs()
    {
        try
        {
            var dir = Path.Combine(_model.Store.Directory, "logs");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Log papkasini ochib bo'lmadi");
        }
    }

    private async Task ChangeLanguageAsync(AgentLanguage language)
    {
        await _model.SetLanguageAsync(AgentLanguages.Code(language));
        AgentStrings.SetLanguage(language);
        BuildLayout(); // matnlar qayta
        if (_model.Current is { } s)
            Apply(s);
        await RefreshEmployeesAsync();
        _saved();
    }

    private void Reapply()
    {
        if (_model.Current is { } s)
            Apply(s);
        _saved();
    }

    private void SetBusy(bool busy)
    {
        _join.IsEnabled = !busy;
        _saveUrls.IsEnabled = !busy && _model.Current is { ServerConfigured: true };
        _continueImport.IsEnabled = !busy;
        _add.IsEnabled = _test.IsEnabled = _save.IsEnabled = _cancel.IsEnabled = !busy;
        var hasTerminal = _model.Current?.TerminalList.Any(t => t.Config.Enabled) == true;
        _capture.IsEnabled = _pushAll.IsEnabled = _wipe.IsEnabled = _fixClock.IsEnabled = !busy && hasTerminal;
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
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Sozlamalar oynasi xatosi");
            var text = AgentStrings.AgentLastError(ex.Message);
            if (_sections[0] is null)
                _loading.Text = text;
            else
                Say(text);
            SetBusy(false);
        }
    }
}
