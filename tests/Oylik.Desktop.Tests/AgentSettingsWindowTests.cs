extern alias agent;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Oylik.Data;
using Oylik.Data.Agent;
using AgentSettingsWindow = agent::Oylik.Agent.SettingsWindow;
using AgentStrings = agent::Oylik.Agent.Resources.AgentStrings;
using AgentUiLanguage = agent::Oylik.Agent.Resources.AgentLanguage;

namespace Oylik.Desktop.Tests;

/// <summary>
/// Agent «Sozlamalar…» oynasi kichik ekranda (mijoz noutbuki 1366×768, yoki 1920×1080 125%) ish maydoni ichida ochiladi va
/// «Ulanish» tugmasi doim ko'rinadi (pastki panel, scroll faqat maydonlar ustida) — aks holda JOIN qilib bo'lmaydi.
/// </summary>
public sealed class AgentSettingsWindowTests : IAsyncLifetime
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-agent-window-tests-" + Guid.NewGuid().ToString("N"));
    private AgentStore _store = null!;

    public async Task InitializeAsync()
    {
        var paths = new AppPaths(_home);
        paths.EnsureCreated();
        _store = new AgentStore(paths);
        await _store.OpenAsync();
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        try { Directory.Delete(_home, true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private async Task<AgentSettingsWindow> OpenAsync(Rect area)
    {
        var window = new AgentSettingsWindow(_store, () => { }, AgentUiLanguage.UzLatn) { WorkingAreaOverride = area };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        await window.SettingsLoaded;
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    /// <summary>Nav tugmasi matni (TextBlock — uzun ru nomlar o'raladi).</summary>
    private static string? NavText(Button b) => (b.Content as TextBlock)?.Text ?? b.Content as string;

    private static Rect WindowRect(Window window)
    {
        var frame = window.FrameSize ?? window.ClientSize;
        return new Rect(window.Position.X, window.Position.Y, frame.Width, frame.Height);
    }

    private static Rect ControlRect(Control control, Window window)
    {
        var origin = control.TranslatePoint(new Point(0, 0), window);
        origin.Should().NotBeNull("tugma oynaning vizual daraxtida");
        return new Rect(origin!.Value, control.Bounds.Size);
    }

    [AvaloniaTheory]
    [InlineData(1366, 728, 1.0)]   // 1366×768, taskbar 40 px
    [InlineData(1920, 1032, 1.25)] // 1920×1080 125% (taskbar 48 px) — DIP'da 1536×825.6
    public async Task Window_stays_inside_the_working_area_and_join_button_is_visible(int widthPx, int heightPx, double scaling)
    {
        var area = new Rect(0, 0, widthPx / scaling, heightPx / scaling);
        var window = await OpenAsync(area);
        try
        {
            window.Bounds.Height.Should().BeLessThanOrEqualTo(area.Height - 2 * AgentSettingsWindow.ScreenMargin, "balandlik ish maydonidan oshmaydi");
            var rect = WindowRect(window);
            rect.Left.Should().BeGreaterThanOrEqualTo(area.Left);
            rect.Top.Should().BeGreaterThanOrEqualTo(area.Top);
            rect.Right.Should().BeLessThanOrEqualTo(area.Right);
            rect.Bottom.Should().BeLessThanOrEqualTo(area.Bottom, "oyna ekrandan tashqariga chiqmaydi");
            // Markazda (yuklangach qayta hisoblangan)
            Math.Abs(rect.Center.X - area.Center.X).Should().BeLessThan(2);
            Math.Abs(rect.Center.Y - area.Center.Y).Should().BeLessThan(2);

            var join = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, AgentStrings.JoinButton));
            join.IsEffectivelyVisible.Should().BeTrue();
            join.Bounds.Width.Should().BeGreaterThan(0);
            var joinRect = ControlRect(join, window);
            new Rect(window.Bounds.Size).Contains(joinRect).Should().BeTrue("«Ulanish» oyna ichida, scroll'siz ko'rinadi");

            var close = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, AgentStrings.AgentStatusClose));
            new Rect(window.Bounds.Size).Contains(ControlRect(close, window)).Should().BeTrue("«Yopish» ham ko'rinadi");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Terminal_tab_shows_its_own_buttons_in_the_footer()
    {
        var window = await OpenAsync(new Rect(0, 0, 1366, 728));
        try
        {
            window.SelectTab(1);
            Dispatcher.UIThread.RunJobs();
            var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
            buttons.Single(b => Equals(b.Content, AgentStrings.TerminalSave)).IsEffectivelyVisible.Should().BeTrue();
            buttons.Single(b => Equals(b.Content, AgentStrings.JoinButton)).IsEffectivelyVisible.Should().BeFalse("Server varag'ining tugmasi");
            WindowRect(window).Bottom.Should().BeLessThanOrEqualTo(728, "varaq almashganda ham ish maydoni ichida");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Bosqich 8 §6: Terminallar varag'i — ro'yxat bo'sh bo'lsa muharrir ochiq; nom/manzil/parol/rejim kiritib «Saqlash» → agent.json
    /// (seriya terminaldan), parol agent.secrets da, ro'yxatda qator «nom · rejim · faol», muharrir yopiladi, «Qo'shish» ko'rinadi.
    /// </summary>
    [AvaloniaFact]
    public async Task Terminal_added_in_the_editor_is_written_to_agent_json_and_listed()
    {
        var model = new AgentSettingsModel(_store, terminalClientFactory: (url, pass) => new Oylik.Data.Terminal.HikTerminalClient(url, "admin", pass, new HttpClient(new FakeTerminal())));
        var window = new AgentSettingsWindow(_store, () => { }, AgentUiLanguage.UzLatn, model) { WorkingAreaOverride = new Rect(0, 0, 1366, 728) };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        await window.SettingsLoaded;
        Dispatcher.UIThread.RunJobs();
        try
        {
            window.SelectTab(1);
            Dispatcher.UIThread.RunJobs();
            var boxes = window.GetVisualDescendants().OfType<TextBox>().ToList();
            boxes.Single(b => b.Watermark == "Asosiy").Text = "Garaj";
            boxes.Single(b => b.Watermark == "192.168.1.2").Text = "192.0.2.77";
            boxes.Single(b => b.PasswordChar == '•').Text = "maxfiy";
            window.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 2; // Faqat kirish
            var save = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, AgentStrings.TerminalSave));
            save.IsEffectivelyVisible.Should().BeTrue("ro'yxat bo'sh — muharrir ochiq");
            save.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 100 && _store.Config.Terminals.Count == 0; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
            }
            Dispatcher.UIThread.RunJobs();

            var t = _store.Config.Terminals.Should().ContainSingle().Subject;
            t.Name.Should().Be("Garaj");
            t.Url.Should().Be("http://192.0.2.77");
            t.Mode.Should().Be(TerminalMode.In);
            t.Serial.Should().Be(FakeTerminal.Serial, "yoqilgan terminal — seriya qurilmadan");
            t.Enabled.Should().BeTrue();
            _store.Secrets.GetTerminalPassword(FakeTerminal.Serial).Should().Be("maxfiy");
            File.ReadAllText(_store.ConfigFile.Path).Should().Contain("\"mode\": \"in\"").And.Contain("<saqlangan>").And.NotContain("maxfiy");

            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text).ToList();
            texts.Should().Contain("Garaj", "karta sarlavhasi");
            texts.Should().Contain(AgentStrings.AgentTerminalStateActive, "holat belgisi (badge)");
            texts.Should().Contain(x => x != null && x.StartsWith(AgentStrings.AgentTerminalModeShort(TerminalMode.In) + " · http://192.0.2.77"), "rejim · manzil · seriya qatori");
            var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
            buttons.Single(b => Equals(b.Content, AgentStrings.AgentTerminalAdd)).IsEffectivelyVisible.Should().BeTrue("muharrir yopildi — «Qo'shish»");
            buttons.Single(b => Equals(b.Content, AgentStrings.TerminalSave)).IsEffectivelyVisible.Should().BeFalse();
            buttons.Should().Contain(b => Equals(b.Content, AgentStrings.AgentTerminalEdit)).And.Contain(b => Equals(b.Content, AgentStrings.AgentTerminalDelete));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>§6: chapda 5 bo'lim; har biri ochiladi, o'z tugmalari pastda; oyna ish maydonidan chiqmaydi.</summary>
    [AvaloniaFact]
    public async Task Sidebar_has_five_sections_and_each_opens_inside_the_screen()
    {
        var window = await OpenAsync(new Rect(0, 0, 1366, 728));
        try
        {
            var nav = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("nav")).ToList();
            nav.Select(NavText).Should().Equal(AgentStrings.AgentTabServer, AgentStrings.AgentTerminalsSection,
                AgentStrings.AgentNavActions, AgentStrings.AgentNavJournal, AgentStrings.AgentNavLanguage);
            nav[0].Classes.Contains("active").Should().BeTrue("boshlang'ich bo'lim — Server (ulanmagan)");
            for (var i = 0; i < AgentSettingsWindow.SectionNames.Length; i++)
            {
                nav[i].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                nav.Select(b => b.Classes.Contains("active")).Should().Equal(Enumerable.Range(0, 5).Select(j => j == i));
                var title = NavText(nav[i]);
                window.GetVisualDescendants().OfType<TextBlock>().Should().Contain(t => t.Classes.Contains("h1") && Equals(t.Text, title), "bo'lim sarlavhasi");
                WindowRect(window).Bottom.Should().BeLessThanOrEqualTo(728);
            }
            // Terminal amallari: yoqilgan terminal yo'q — tugmalar o'chiq, ogohlantirish
            window.SelectTab(AgentSettingsWindow.ActionsSection);
            Dispatcher.UIThread.RunJobs();
            var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
            buttons.Single(b => Equals(b.Content, AgentStrings.AgentActionCapture)).IsEnabled.Should().BeFalse();
            buttons.Single(b => Equals(b.Content, AgentStrings.AgentActionWipe)).IsEnabled.Should().BeFalse();
            window.GetVisualDescendants().OfType<TextBlock>().Should().Contain(t => Equals(t.Text, AgentStrings.AgentActionNoTerminal));
            // Jurnal: log yo'q — «Hali yozuv yo'q.»; tugmalar pastda
            window.SelectTab(AgentSettingsWindow.JournalSection);
            Dispatcher.UIThread.RunJobs();
            window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, AgentStrings.AgentJournalRefresh)).IsEffectivelyVisible.Should().BeTrue();
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>§6 Til: tanlov agent.db ga yoziladi va oyna matnlari darhol almashadi.</summary>
    [AvaloniaFact]
    public async Task Language_section_switches_texts_and_persists()
    {
        var window = await OpenAsync(new Rect(0, 0, 1366, 728));
        try
        {
            window.SelectTab(AgentSettingsWindow.LanguageSection);
            Dispatcher.UIThread.RunJobs();
            var radios = window.GetVisualDescendants().OfType<RadioButton>().ToList();
            radios.Should().HaveCount(3);
            radios[0].IsChecked.Should().BeTrue("uz-Latn — standart");
            radios[2].IsChecked = true; // Русский
            for (var i = 0; i < 100 && _store.State.Language != "ru"; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(30);
            }
            Dispatcher.UIThread.RunJobs();
            _store.State.Language.Should().Be("ru");
            window.Title.Should().Be("Oylik агент — настройки");
            window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("nav")).Select(NavText)
                .Should().Contain("Терминалы").And.Contain("Язык");
        }
        finally
        {
            window.Close();
            AgentStrings.SetLanguage(AgentUiLanguage.UzLatn);
        }
    }

    /// <summary>Soxta Hikvision: deviceInfo (seriya), attendanceMode GET/PUT, keyCfg — «Saqlash» uchun yetarli.</summary>
    private sealed class FakeTerminal : HttpMessageHandler
    {
        public const string Serial = "WINDOWSERIAL1";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/ISAPI/System/deviceInfo", StringComparison.Ordinal))
                return Task.FromResult(Text($"<DeviceInfo><model>DS-TEST</model><serialNumber>{Serial}</serialNumber><firmwareVersion>V1</firmwareVersion></DeviceInfo>", "application/xml"));
            if (path.EndsWith("/ISAPI/AccessControl/Configuration/attendanceMode", StringComparison.Ordinal))
                return Task.FromResult(Text(request.Method == HttpMethod.Get ? "{\"AttendanceMode\":{\"mode\":\"disable\"}}" : "{}", "application/json"));
            if (path.Contains("/ISAPI/AccessControl/keyCfg/", StringComparison.Ordinal))
                return Task.FromResult(Text("{}", "application/json"));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent(path) });
        }

        private static HttpResponseMessage Text(string body, string type) =>
            new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) };
    }
}
