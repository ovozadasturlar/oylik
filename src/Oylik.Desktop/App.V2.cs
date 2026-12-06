using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;
using Oylik.Client;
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
    private void StartV2(IClassicDesktopStyleApplicationLifetime desktop, ClientHome home)
    {
        var args = desktop.Args;
        var snapshot = SnapshotArgs(args);
        var settings = ServerSettings.Read(home) ?? throw new InvalidOperationException("server.json o'qilmadi.");
        // --server <url> (snapshot): manzilni almashtirish — kalit/o'rnatma server.json dan
        if (ArgValue(args, "--server") is { } url)
            settings = settings with { LocalUrl = null, GlobalUrl = url };

        var ui = UiSettings.Read(home);
        Strings.SetLanguage(UiLanguages.Parse(ArgValue(args, "--lang") ?? ui.Language));
        var theme = ParseTheme(ArgValue(args, "--theme")) ?? ui.Theme;
        ApplyTheme(theme);

        var api = new OylikApi(settings, log: m => Log.Information("{Message}", m));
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
            }
            shell.ShowMissing("Connection refused (192.0.2.10:5000)");
            shell.RetryText = Strings.ServerRetryIn(5);
            await Task.Delay(300);
            Render(window, Path.Combine(folder, "V2-ServerMissing-over-workspace.png"));
        }
        desktop.Shutdown();
    }
}
