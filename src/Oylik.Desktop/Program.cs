using Avalonia;
using Serilog;

namespace Oylik.Desktop;

/// <summary>AppData tayyorlash (B2.8): faqat papka va logs — baza/zaxira papkasi yaratilmaydi (server.json, ui.json — keyin).</summary>
public static class DesktopHome
{
    /// <summary>Qaytaradi: log papkasi.</summary>
    public static string Prepare(Client.ClientHome home)
    {
        home.EnsureCreated();
        return home.Logs;
    }
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // B2.8: eski bazani eksport qilish — alohida vosita (tools/Oylik.LegacyExport); bu yerda faqat yo'naltiruvchi xabar
        if (Array.IndexOf(args, "--export-legacy") >= 0)
        {
            Console.Error.WriteLine("Eski baza eksporti endi alohida vositada: Oylik.LegacyExport.exe <oylik.db> <chiqish.json>");
            return 2;
        }

        // AppData'da faqat server.json, ui.json, logs (baza/zaxira papkasi yaratilmaydi)
        var logs = DesktopHome.Prepare(Client.ClientHome.Default);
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
