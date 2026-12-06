using Oylik.Legacy.Export;

namespace Oylik.LegacyExport;

/// <summary>
/// <c>Oylik.LegacyExport.exe &lt;oylik.db&gt; &lt;chiqish.json&gt;</c> — faqat berilgan bazani O'QIYDI (nusxasini bering),
/// JSON va yonida <c>.summary.json</c> (jadval qator sonlari, oy yig'indilari — import-legacy javobi bilan solishtirish uchun) yozadi.
/// Eski ko'rinish <c>--export-legacy &lt;oylik.db&gt; &lt;chiqish.json&gt;</c> ham qabul qilinadi. Chiqish kodi: 0 — tayyor, 1 — xato, 2 — foydalanish.
/// </summary>
internal static class Program
{
    public static int Main(string[] args) =>
        LegacyExporter.RunCliAsync(LegacyExporter.CliArgs(args), TimeProvider.System, Console.Out).GetAwaiter().GetResult();
}
