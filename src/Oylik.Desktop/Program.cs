using Avalonia;
using Oylik.Data;
using Serilog;

namespace Oylik.Desktop;

/// <summary>AppData tayyorlash (B2): v2 — faqat logs (server.json/ui.json fayllari); eski qobiq — baza, logs, backups.</summary>
public static class DesktopHome
{
    /// <summary>Qaytaradi: log papkasi.</summary>
    public static string Prepare(Client.ClientHome home, AppPaths legacy)
    {
        if (home.IsV2)
        {
            home.EnsureCreated();
            return home.Logs;
        }
        legacy.EnsureCreated();
        return legacy.Logs;
    }
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Ko'chirish (Bosqich 7): faqat berilgan bazani o'qiydi va JSON yozadi — oyna ochilmaydi, %LOCALAPPDATA%\Oylik ga tegilmaydi.
        if (Array.IndexOf(args, "--export-legacy") >= 0)
            return Data.Legacy.LegacyExporter.RunCliAsync(args, TimeProvider.System, Console.Out).GetAwaiter().GetResult();

        // B2: server.json bor — v2 qobiq; AppData'da baza/zaxira papkasi yaratilmaydi (faqat server.json, ui.json, logs)
        var logs = DesktopHome.Prepare(Client.ClientHome.Default, AppPaths.Default);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(logs, "oylik-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14)
            .CreateLogger();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception");

        try
        {
            Log.Information("Oylik ishga tushdi");
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Fatal");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
