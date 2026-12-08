using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Serilog;

namespace Oylik.Desktop;

/// <summary>
/// B2: v2 qobiq — <c>server.json</c> bor bo'lsa (<see cref="ClientHome.IsV2"/>). Lokal baza ochilmaydi va yaratilmaydi
/// (aralash holat yo'q): AppData'da faqat server.json, ui.json, logs.
/// </summary>
public partial class App
{
    /// <summary>
    /// B2.7: yangi o'rnatish — birinchi ekran (<see cref="SetupWindow"/>). server.json yozilgach shu jarayonda v2 qobiq ochiladi.
    /// <c>--snapshot &lt;papka&gt;</c> bilan — ekranni chizadi va chiqadi (serverga murojaatsiz).
    /// </summary>
    private void StartSetup(IClassicDesktopStyleApplicationLifetime desktop, ClientHome home)
    {
        var args = desktop.Args;
        var ui = UiSettings.Read(home);
        Strings.SetLanguage(UiLanguages.Parse(ArgValue(args, "--lang") ?? ui.Language));
        ApplyTheme(ParseTheme(ArgValue(args, "--theme")) ?? ui.Theme);
        var vm = new SetupViewModel(home);
        var window = new SetupWindow { DataContext = vm };
        vm.CopyToClipboard = text => window.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
        var dialogs = new Services.Dialogs(() => window);
        vm.ConfirmNewInstallation = text => dialogs.ConfirmAsync(text, Strings.SetupRegister, defaultNo: true);
        vm.Completed += () =>
        {
            var shell = StartV2(desktop, home);
            shell.Show();
            window.Close();
        };
        desktop.MainWindow = window;
        if (SnapshotArgs(args) is { } folder)
            window.Opened += async (_, _) =>
            {
                // --server <url>: «Tekshirish» natijasi bilan; OYLIK_SNAPSHOT_REGKEY (muhitda) — haqiqiy ro'yxatdan o'tish → parol ekrani
                Directory.CreateDirectory(folder);
                if (ArgValue(args, "--server") is { } url)
                {
                    vm.GlobalUrl = url;
                    await vm.CheckCommand.ExecuteAsync(null);
                }
                await Task.Delay(400);
                Render(window, Path.Combine(folder, "V2-Setup.png"));
                vm.IsJoin = false;
                vm.CompanyName = "Demo korxona 2";
                await Task.Delay(200);
                Render(window, Path.Combine(folder, "V2-Setup-register.png"));
                if (Environment.GetEnvironmentVariable("OYLIK_SNAPSHOT_REGKEY") is { Length: > 0 } key)
                {
                    vm.RegistrationKey = key;
                    vm.ConfirmNewInstallation = null; // snapshot — modal tasdiq oynasisiz
                    await vm.SubmitCommand.ExecuteAsync(null);
                    await Task.Delay(200);
                    Render(window, Path.Combine(folder, "V2-Setup-password.png"));
                }
                desktop.Shutdown();
            };
    }

    private Window StartV2(IClassicDesktopStyleApplicationLifetime desktop, ClientHome home)
    {
        var args = desktop.Args;
        var snapshot = SnapshotArgs(args);
        var settings = ServerSettings.Read(home) ?? throw new InvalidOperationException("server.json o'qilmadi.");
        // --server <url> (snapshot): manzilni almashtirish — kalit/o'rnatma server.json dan
        var serverArg = ArgValue(args, "--server");
        if (serverArg is not null)
            settings = settings with { LocalUrl = null, GlobalUrl = serverArg };

        var ui = UiSettings.Read(home);
        Strings.SetLanguage(UiLanguages.Parse(ArgValue(args, "--lang") ?? ui.Language));
        var theme = ParseTheme(ArgValue(args, "--theme")) ?? ui.Theme;
        ApplyTheme(theme);

        // B4 (3d): server IP'si o'zgarsa — LAN'dan server ID bo'yicha topiladi va server.json ga yoziladi (snapshot/--server — yo'q)
        var persistent = snapshot is null && serverArg is null;
        var api = new OylikApi(settings, log: m => Log.Information("{Message}", m),
            discovery: persistent ? new ServerDiscovery() : null,
            saveSettings: persistent ? s => s.Write(home) : null);
        var shell = new ShellViewModel(api, settings, snapshot is null ? home : null) { ApplyTheme = ApplyTheme, Theme = theme };
        shell.IsDarkActual = ActualThemeVariant == ThemeVariant.Dark;
        ActualThemeVariantChanged += (_, _) =>
        {
            Views.Palette.Refresh();
            shell.IsDarkActual = ActualThemeVariant == ThemeVariant.Dark;
        };
        var window = new ShellWindow { DataContext = shell };
        shell.Dialogs = new Services.Dialogs(() => window);
        desktop.MainWindow = window;
        desktop.Exit += (_, _) =>
        {
            shell.Dispose();
            // UI oqimini band qilmay (SignalR yopilishi shu oqimga qaytmoqchi bo'ladi — deadlock), ko'pi bilan 3 s
            Task.Run(() => api.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
        };
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Error(e.Exception, "UI exception");
            e.Handled = true;
        };
        window.Opened += async (_, _) =>
        {
            Log.Information("v2 qobiq: {Local} / {Global}", settings.LocalUrl, settings.GlobalUrl);
            await shell.StartAsync();
            if (snapshot is not null)
                await TakeV2SnapshotsAsync(desktop, window, shell, snapshot, ArgValue(args, "--login"));
        };
        return window;
    }

    /// <summary>
    /// <c>Oylik.exe --snapshot &lt;papka&gt; [--server &lt;url&gt;] --login &lt;login&gt;</c>; parol — faqat <c>OYLIK_SNAPSHOT_PASSWORD</c>
    /// muhit o'zgaruvchisidan (buyruq tarixiga tushmasin). Kirish, har bo'lim va «Server yo'q» qatlami chiziladi.
    /// </summary>
    private static async Task TakeV2SnapshotsAsync(IClassicDesktopStyleApplicationLifetime desktop, Window window, ShellViewModel shell,
        string folder, string? login)
    {
        Directory.CreateDirectory(folder);
        await Task.Delay(500);
        Render(window, Path.Combine(folder, $"V2-{shell.Overlay}.png"));
        var password = Environment.GetEnvironmentVariable("OYLIK_SNAPSHOT_PASSWORD");
        if (shell.IsLogin && login is not null && !string.IsNullOrEmpty(password))
        {
            shell.Login = login;
            shell.Password = "x"; // xato holat (matn va joylashuv)
            await shell.SignInAsync();
            await Task.Delay(300);
            Render(window, Path.Combine(folder, "V2-Login-error.png"));

            shell.Password = password;
            await shell.SignInAsync();
            foreach (var item in shell.Nav.ToList())
            {
                shell.Navigate(item.Page);
                await Task.WhenAny(shell.FirstLoadAsync(item.Page), Task.Delay(TimeSpan.FromSeconds(15)));
                await Task.Delay(400);
                Render(window, Path.Combine(folder, $"V2-{item.Page}.png"));
                if (shell.CurrentPage is PayrollPageViewModel payroll && payroll.Rows.Count > 0)
                    await SnapshotPdfsAsync(window, payroll, folder);
                if (shell.CurrentPage is SettingsPageViewModel settingsPage)
                    await SnapshotSettingsCardsAsync(window, settingsPage, folder);
            }
            shell.ShowMissing("Connection refused (192.0.2.10:5000)");
            shell.RetryText = Strings.ServerRetryIn(5);
            await Task.Delay(300);
            Render(window, Path.Combine(folder, "V2-ServerMissing-over-workspace.png"));
        }
        desktop.Shutdown();
    }

    /// <summary>
    /// 0.3.5: Sozlamalar sahifasi uzun — «Telefonlar» va «Kompyuterlar» kartalari alohida kadrda (sahifa karta boshiga suriladi):
    /// avval sukut holatida (uzilgan/bekor qilinganlar yig'ilgan), keyin guruhlar ochiq — <c>V2-Settings-Phones[-open].png</c>,
    /// <c>V2-Settings-Computers[-open].png</c>. Tugagach sahifa avvalgi holatiga qaytadi.
    /// </summary>
    private static async Task SnapshotSettingsCardsAsync(Window window, SettingsPageViewModel page, string folder)
    {
        if (window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Name == "Scroller") is not { Content: Visual content } scroller)
            return;
        foreach (var open in new[] { false, true })
        {
            page.ShowInactiveDevices = page.ShowRevokedComputers = open;
            foreach (var name in new[] { "Phones", "Computers" })
            {
                await Task.Delay(200);
                if (content.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name + "Card" && c.IsEffectivelyVisible) is not { } card)
                    continue;
                scroller.Offset = new Vector(0, Math.Max(0, (card.TranslatePoint(default, content)?.Y ?? 0) - 16));
                await Task.Delay(300);
                Render(window, Path.Combine(folder, $"V2-Settings-{name}{(open ? "-open" : "")}.png"));
            }
        }
        page.ShowInactiveDevices = page.ShowRevokedComputers = false;
        scroller.Offset = default;
    }

    /// <summary>
    /// TZ 5.11 snapshot: hisob varaqasi (birinchi qator) va vedomost — haqiqiy oldindan ko'rish oynasi (PDF + sahifa rasmlari,
    /// shriftlar exe ichidan) → «PDF saqlash» yo'li bilan <c>V2-&lt;fayl&gt;.pdf</c> va oyna PNG. Publish qilingan exe yolg'iz
    /// turganda ham PDF yasalishini tekshirish uchun (QuestPDF'ning Lato fayli publish'ga kirmaydi).
    /// </summary>
    private static async Task SnapshotPdfsAsync(Window owner, PayrollPageViewModel payroll, string folder)
    {
        var previous = payroll.PdfViewer;
        var index = 0;
        payroll.PdfViewer = async (title, slips, sheet, fileName) =>
        {
            var preview = new Views.PayslipPreviewWindow(title, slips, sheet, new MonthKey(payroll.Period!.Year, payroll.Period.Month), fileName);
            preview.Show(owner);
            var ok = await Task.WhenAny(preview.Rendered, Task.Delay(TimeSpan.FromSeconds(30))) == preview.Rendered && await preview.Rendered;
            await Task.Delay(300);
            index++;
            Render(preview, Path.Combine(folder, $"V2-Pdf-{index}.png"));
            if (ok)
                await preview.SaveToAsync(Path.Combine(folder, $"V2-Pdf-{index}-{fileName}"));
            Log.Information("Snapshot PDF {Index}: {File} {Result}", index, fileName, ok ? "saqlandi" : "XATO");
            preview.Close();
        };
        try
        {
            await payroll.ShowPayslipAsync(payroll.Rows[0]);
            await payroll.ShowSheetAsync();
        }
        finally
        {
            payroll.PdfViewer = previous;
        }
    }
}
