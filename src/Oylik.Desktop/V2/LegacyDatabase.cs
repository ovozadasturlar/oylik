using Oylik.Client;

namespace Oylik.Desktop.V2;

/// <summary>
/// B2.8: eski (B2.7 gacha) lokal baza fayli <c>oylik.db</c> — v2 uni o'qimaydi. Birinchi ekranda topilsa ogohlantiriladi
/// (serverga ko'chirilgan bo'lishi kerak — <c>Oylik.LegacyExport</c> + import-legacy); ulangach <c>backups\pre-v2-&lt;sana&gt;\</c> ga
/// ko'chiriladi (o'chirilmaydi — qaytarish yo'li).
/// </summary>
public static class LegacyDatabase
{
    private static readonly string[] Suffixes = ["", "-wal", "-shm", "-journal"];

    public static string PathIn(ClientHome home) => Path.Combine(home.Root, "oylik.db");

    public static bool Exists(ClientHome home) => File.Exists(PathIn(home));

    /// <summary>Fayllarni zaxira papkasiga ko'chiradi (yarim ko'chsa — qaytaradi); papka yo'lini qaytaradi, baza yo'q bo'lsa null.</summary>
    public static string? MoveToBackup(ClientHome home, DateTimeOffset now)
    {
        if (!Exists(home))
            return null;
        var backups = Path.Combine(home.Root, "backups");
        var folder = Path.Combine(backups, $"pre-v2-{now:yyyyMMdd-HHmmss}");
        for (var i = 2; Directory.Exists(folder); i++)
            folder = Path.Combine(backups, $"pre-v2-{now:yyyyMMdd-HHmmss}-{i}");
        Directory.CreateDirectory(folder);
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var suffix in Suffixes)
            {
                var from = PathIn(home) + suffix;
                if (!File.Exists(from))
                    continue;
                var to = Path.Combine(folder, Path.GetFileName(from));
                File.Move(from, to);
                moved.Add((from, to));
            }
        }
        catch
        {
            foreach (var (from, to) in moved)
                File.Move(to, from);
            Directory.Delete(folder);
            throw;
        }
        return folder;
    }
}
