using Avalonia;
using Oylik.Data;
using Serilog;

namespace Oylik.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Ko'chirish (Bosqich 7): faqat berilgan bazani o'qiydi va JSON yozadi — oyna ochilmaydi, %LOCALAPPDATA%\Oylik ga tegilmaydi.
        if (Array.IndexOf(args, "--export-legacy") >= 0)
            return Data.Legacy.LegacyExporter.RunCliAsync(args, TimeProvider.System, Console.Out).GetAwaiter().GetResult();

        AppPaths.Default.EnsureCreated();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(AppPaths.Default.Logs, "oylik-.log"),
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
