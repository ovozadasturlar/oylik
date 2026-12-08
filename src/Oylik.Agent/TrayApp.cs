using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.Hosting;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Agent.Resources;
using Serilog;

namespace Oylik.Agent;

/// <summary>
/// Agentning tizim tray ikonasi (asosiy oynasiz Avalonia ilova). Faqat interaktiv sessiyada (Startup rejimi) ishga tushadi.
/// Ikona rangi — holat (yashil/sariq/qizil/kulrang nuqta), tooltip — qisqa holat, o'ng tugma — menyu,
/// bosilganda — kichik holat oynasi. Ma'lumot worker'dan <see cref="AgentStatusFeed"/> orqali keladi — bitta jarayonda to'g'ridan,
/// §4 <paramref name="remote"/> rejimida xizmatdan pipe orqali (<see cref="AgentPipeFeed"/>); «Chiqish» u holda faqat trayni yopadi.
/// </summary>
/// <param name="host">Birlashgan rejimda host (to'xtasa tray yopiladi); tray-only/snapshot — null.</param>
/// <param name="openSettings">0.3.4: ishga tushishda «Sozlamalar…» ochilsin (argumentsiz ishga tushirildi, dvigatel — xizmat). Serverga
/// ulanmagan agentda (A2) baribir ochiladi — Server bo'limi, dvigatel sozlamani yuklab birinchi holatni bergach (<see cref="SettingsOnStart"/>).</param>
/// <param name="trayPipe">A1: kompyuter bo'yicha tray kanali (<see cref="AgentPipe.TrayName"/>) — takror ishga tushirish shu yerga
/// «Sozlamalar…» buyrug'ini yuboradi; null — kanal ochilmaydi (snapshot).</param>
public sealed class TrayApp(AppPaths paths, AgentStore store, AgentStatusFeed feed, IHostApplicationLifetime? host, bool remote, bool openSettings = false,
    string? trayPipe = null) : Application
{
    /// <summary>Windows tray tooltip chegarasi (NOTIFYICONDATA.szTip = 128 belgi).</summary>
    private const int TooltipMax = 127;

    private readonly Dictionary<AgentHealth, WindowIcon> _icons = [];
    private TrayIcon? _tray;
    private NativeMenuItem? _terminalItem, _eventsItem, _serverItem, _statusItem, _settingsItem, _logsItem, _exitItem;
    private StatusWindow? _window;
    private SettingsWindow? _settings;
    private IClassicDesktopStyleApplicationLifetime? _lifetime;
    private AgentPipeServer? _pipe;
    private SettingsOnStart? _settingsOnStart;

    public override void Initialize()
    {
        // Desktop bilan bir xil uslub: Semi mavzusi + AppStyles (link). Tizim mavzusi (yorug'/qorong'i) bo'yicha.
        Styles.Add(new Semi.Avalonia.SemiTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Oylik.Agent/")) { Source = new Uri("avares://Oylik.Agent/Styles/AppStyles.axaml") });
        RequestedThemeVariant = ThemeVariant.Default;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            _lifetime = lifetime;
            lifetime.Exit += (_, _) =>
            {
                _tray?.Dispose(); // ikona tray'da "arvoh" bo'lib qolmasin
                _pipe?.Dispose();
                _settingsOnStart?.Dispose();
            };
            // Host o'zi to'xtasa (service stop / yiqilish) — tray ham yopiladi.
            host?.ApplicationStopping.Register(() => Dispatcher.UIThread.Post(() => lifetime.Shutdown()));
            if (AgentArgs.SnapshotOf(lifetime.Args ?? []) is { } folder)
            {
                _ = SnapshotAsync(folder); // UI'ni ko'rish: Sozlamalar oynasi 3 tilda PNG → chiqish
                base.OnFrameworkInitializationCompleted();
                return;
            }
        }

        _terminalItem = new NativeMenuItem { IsEnabled = false };
        _eventsItem = new NativeMenuItem { IsEnabled = false };
        _serverItem = new NativeMenuItem { IsEnabled = false };
        _statusItem = new NativeMenuItem();
        _statusItem.Click += (_, _) => ShowStatus();
        _settingsItem = new NativeMenuItem();
        _settingsItem.Click += (_, _) => ShowSettings();
        _logsItem = new NativeMenuItem();
        _logsItem.Click += (_, _) => OpenLogs();
        _exitItem = new NativeMenuItem();
        _exitItem.Click += (_, _) => Exit();

        var menu = new NativeMenu();
        foreach (var item in new NativeMenuItemBase[]
                 {
                     _terminalItem, _eventsItem, _serverItem, new NativeMenuItemSeparator(),
                     _statusItem, _settingsItem, _logsItem, new NativeMenuItemSeparator(), _exitItem,
                 })
            menu.Add(item);

        _tray = new TrayIcon { Menu = menu, IsVisible = true };
        _tray.Clicked += (_, _) => ShowStatus();
        TrayIcon.SetIcons(this, [_tray]);

        feed.Changed += status => Dispatcher.UIThread.Post(() => Update(status));
        Update(feed.Current);
        if (trayPipe is not null)
        {
            _pipe = new AgentPipeServer(trayPipe, () => feed.Current, feed.RequestRefresh, remote ? "Tray" : "Combined", m => Log.Information("{Message}", m),
                settings: () => Dispatcher.UIThread.Post(() => ShowSettings()), home: paths.Root);
            _pipe.Start();
        }
        // A2: qaror dvigatel holatidan (sozlama yuklangach), trayning hali yuklanmagan store'idan emas.
        _settingsOnStart = new SettingsOnStart(feed, openSettings, requested =>
        {
            Log.Information(requested ? "Sozlamalar ochildi (takror ishga tushirish)" : "Agent serverga ulanmagan — Sozlamalar → Server ochildi");
            Dispatcher.UIThread.Post(() => ShowSettings(), DispatcherPriority.Background);
        });
        base.OnFrameworkInitializationCompleted();
    }

    private void Update(AgentStatus status)
    {
        AgentStrings.SetLanguage(AgentLanguages.Parse(status.Language));
        var lines = StatusLines(status, remote && !feed.ServiceReachable);
        if (_tray is not null)
        {
            _tray.Icon = IconFor(status.Health);
            var tip = string.Join("\n", [AgentStrings.AgentTrayTitle, .. lines]);
            _tray.ToolTipText = tip.Length <= TooltipMax ? tip : tip[..(TooltipMax - 1)] + "…";
        }
        _terminalItem!.Header = lines.ElementAtOrDefault(0) ?? "";
        _eventsItem!.Header = lines.ElementAtOrDefault(1) ?? "";
        _serverItem!.Header = lines.ElementAtOrDefault(2) ?? "";
        _serverItem.IsVisible = lines.Count > 2;
        _statusItem!.Header = AgentStrings.AgentMenuStatus;
        _settingsItem!.Header = AgentStrings.AgentMenuSettings;
        _logsItem!.Header = AgentStrings.AgentMenuLogs;
        _exitItem!.Header = remote ? AgentStrings.AgentMenuExitTray : AgentStrings.AgentMenuExit;
        _window?.Show(status, remote && !feed.ServiceReachable);
    }

    /// <summary>Qisqa holat: terminal, bugungi voqealar, server (hali tick bo'lmasa — «Ishga tushmoqda…»); xizmat javob bermasa — birinchi qator.</summary>
    internal static IReadOnlyList<string> StatusLines(AgentStatus s, bool serviceUnreachable = false)
    {
        var lines = s.UpdatedAt is null
            ? new List<string> { AgentStrings.AgentStarting }
            : [AgentStrings.AgentTerminalLine(s), AgentStrings.AgentEventsToday(s.TodayEvents),
               s.ServerConfigured ? $"{AgentStrings.AgentServerLine(s)} · {AgentStrings.AgentRealtimeLine(s)}" : AgentStrings.AgentServerLine(s)];
        if (serviceUnreachable)
            lines.Insert(0, AgentStrings.AgentServiceUnreachable);
        return lines;
    }

    private void ShowStatus()
    {
        if (_window is { IsVisible: true })
        {
            _window.Activate();
            return;
        }
        _window = new StatusWindow();
        _window.Closed += (_, _) => _window = null;
        _window.Show(feed.Current, remote && !feed.ServiceReachable);
        _window.Show();
        _window.Activate();
    }

    /// <summary>Reja #2: «Sozlamalar…» — JOIN + terminal (bitta nusxa). Saqlangach worker darhol tick qiladi.</summary>
    private void ShowSettings()
    {
        if (_settings is { IsVisible: true })
        {
            if (_settings.WindowState == WindowState.Minimized)
                _settings.WindowState = WindowState.Normal;
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(store, saved: feed.RequestRefresh);
        _settings.Closed += (_, _) =>
        {
            _settings = null;
            feed.RequestRefresh(); // oyna yopilgach agent yangi sozlama bilan ishlasin
        };
        _settings.Show();
        _settings.Activate();
    }

    /// <summary><c>--snapshot &lt;papka&gt;</c>: Sozlamalar oynasini har tilda PNG ga chizadi va agentni yopadi (desktopdagi kabi, UI tekshiruvi uchun).</summary>
    private async Task SnapshotAsync(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var language in new[] { AgentLanguage.UzLatn, AgentLanguage.UzCyrl, AgentLanguage.Ru })
            {
                var window = new SettingsWindow(store, () => { }, language);
                window.Show();
                await window.SettingsLoaded;
                for (var section = 0; section < SettingsWindow.SectionNames.Length; section++) // server, terminals, actions, journal, language
                {
                    window.SelectTab(section);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); // layout tugasin
                    var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
                    using var bitmap = new RenderTargetBitmap(size);
                    bitmap.Render(window);
                    bitmap.Save(Path.Combine(folder, $"agent-settings-{SettingsWindow.SectionNames[section]}-{AgentLanguages.Code(language)}.png"));
                }
                window.Close();
            }
            Log.Information("Snapshot: {Folder}", folder);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Snapshot xatosi");
        }
        finally
        {
            _lifetime?.Shutdown();
        }
    }

    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(paths.Logs);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{paths.Logs}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Log papkasini ochib bo'lmadi");
        }
    }

    private void Exit()
    {
        Log.Information("Tray: foydalanuvchi agentni to'xtatdi");
        _window?.Close();
        _settings?.Close();
        _lifetime?.Shutdown(); // Program host'ni to'xtatadi
    }

    /// <summary>Ilova ikonasi + pastki o'ng burchakda holat rangidagi nuqta.</summary>
    private WindowIcon IconFor(AgentHealth health)
    {
        if (_icons.TryGetValue(health, out var cached))
            return cached;
        const int size = 64;
        using var logo = new Bitmap(AssetLoader.Open(new Uri("avares://Oylik.Agent/Assets/oylik-256.png")));
        using var target = new RenderTargetBitmap(new PixelSize(size, size));
        using (var ctx = target.CreateDrawingContext())
        {
            ctx.DrawImage(logo, new Rect(logo.Size), new Rect(0, 0, size, size));
            var color = health switch
            {
                AgentHealth.Ok => Color.FromRgb(0x22, 0xA5, 0x4B),
                AgentHealth.Warning => Color.FromRgb(0xF2, 0xA9, 0x00),
                AgentHealth.Error => Color.FromRgb(0xD9, 0x30, 0x25),
                _ => Color.FromRgb(0x8A, 0x8F, 0x98),
            };
            ctx.DrawEllipse(new SolidColorBrush(color), new Pen(Brushes.White, 4), new Point(size - 17, size - 17), 15, 15);
        }
        using var stream = new MemoryStream();
        target.Save(stream);
        stream.Position = 0;
        var icon = new WindowIcon(stream);
        _icons[health] = icon;
        return icon;
    }

    /// <summary>Ikona bosilganda chiqadigan kichik holat oynasi (fokus yo'qolsa yopiladi).</summary>
    private sealed class StatusWindow : Window
    {
        private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, FontSize = 15 };
        private readonly StackPanel _lines = new() { Spacing = 4 };
        private readonly Button _close = new() { HorizontalAlignment = HorizontalAlignment.Right };

        public StatusWindow()
        {
            Title = AgentStrings.AgentTrayTitle;
            Width = 340;
            SizeToContent = SizeToContent.Height;
            CanResize = false;
            ShowInTaskbar = false;
            Topmost = true;
            SystemDecorations = SystemDecorations.BorderOnly;
            WindowStartupLocation = WindowStartupLocation.Manual;
            _close.Click += (_, _) => Close();
            Content = new Border
            {
                Padding = new Thickness(16),
                Child = new StackPanel { Spacing = 10, Children = { _title, _lines, _close } },
            };
            Deactivated += (_, _) => Close();
            Opened += (_, _) => PlaceNearTray(); // o'lcham ma'lum bo'lgach
        }

        public void Show(AgentStatus status, bool serviceUnreachable = false)
        {
            _title.Text = AgentStrings.AgentTrayTitle;
            _close.Content = AgentStrings.AgentStatusClose;
            _lines.Children.Clear();
            foreach (var line in StatusLines(status, serviceUnreachable))
                _lines.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
            foreach (var error in new[] { status.TerminalError, status.SyncError, status.ConfigError })
                if (error is { Length: > 0 })
                    _lines.Children.Add(new TextBlock
                    {
                        Text = AgentStrings.AgentLastError(error.Length > 200 ? error[..200] + "…" : error),
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.7,
                        FontSize = 12,
                    });
        }

        /// <summary>Ekranning ish maydoni pastki o'ng burchagiga (tray yoniga).</summary>
        public void PlaceNearTray()
        {
            if (Screens.Primary is not { } screen)
                return;
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            var width = (int)(Width * scale);
            var height = (int)(ClientSize.Height * scale);
            Position = new PixelPoint(area.Right - width - (int)(12 * scale), area.Bottom - height - (int)(12 * scale));
        }
    }
}
