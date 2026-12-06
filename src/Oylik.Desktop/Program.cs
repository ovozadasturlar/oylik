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

/// <summary>
/// B2.8: eski qobiq bilan ketgan buyruq qatori kalitlari — jim e'tiborsiz qoldirilmaydi, yangi yo'lga yo'naltiruvchi xabar
/// (dasturchi/o'tkazish uchun, UI matni emas). Amaldagilar: <c>--snapshot &lt;papka&gt; [--lang …] [--theme …] [--server &lt;url&gt;]
/// [--login &lt;login&gt;]</c> (App.axaml.cs).
/// </summary>
public static class DesktopArgs
{
    public const string ExportLegacyMoved =
        "Eski baza eksporti endi alohida vositada: Oylik.LegacyExport.exe <oylik.db> <chiqish.json>";

    public const string SnapshotSeedMoved =
        "Ma'lumotli snapshot endi DemoServer orqali (lokal baza yo'q): dotnet run --project tools/Oylik.DemoServer -- " +
        "[--seed docs/sample.xlsx] [--now 2026-10-13T10:30+05:00] --snapshot <papka> [--lang ru] [--theme dark] [--setup]. " +
        "--switch-lang/--switch-theme o'rniga --lang/--theme bilan alohida yurgizing.";

    /// <summary>Olib tashlangan kalit bo'lsa — yo'naltiruvchi xabar, aks holda null.</summary>
    public static string? Retired(string[] args)
    {
        if (Array.IndexOf(args, "--export-legacy") >= 0)
            return ExportLegacyMoved;
        if (args.Any(a => a is "--seed" or "--switch-lang" or "--switch-theme"))
            return SnapshotSeedMoved;
        return null;
    }
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // B2.8: eski qobiq kalitlari (--export-legacy → tools/Oylik.LegacyExport; --seed/--switch-* → tools/Oylik.DemoServer)
        if (DesktopArgs.Retired(args) is { } moved)
        {
            Console.Error.WriteLine(moved);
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
