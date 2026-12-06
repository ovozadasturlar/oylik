using Microsoft.Data.Sqlite;
using Oylik.Client;
using Oylik.Core.Domain;
using Oylik.Data;

namespace Oylik.Desktop.Services;

/// <summary>
/// B2.7: eski qobiqdan v2 ga o'tish (Sozlamalar → Server → «Yangi rejimga o'tish»). <c>server.json</c> mavjud sozlamalardan
/// (manzillar, DPAPI kalit — o'sha himoyalangan ko'rinishda, InstallationId, ServerId) yoziladi; <c>oylik.db</c> (+ -wal/-shm)
/// <c>backups\pre-v2-&lt;sana&gt;\</c> ga ko'chiriladi — keyingi ishga tushishda <see cref="ClientHome.IsV2"/> bo'ladi va lokal baza ochilmaydi.
/// Tartib: avval baza ko'chadi, keyin server.json — ko'chirib bo'lmasa server.json yozilmaydi (eski qobiq o'z bazasi bilan qoladi).
/// </summary>
public static class V2Switch
{
    private static readonly string[] DatabaseSuffixes = ["", "-wal", "-shm", "-journal"];

    /// <summary>Kalitsiz (ulanmagan) yoki kalit boshqa Windows foydalanuvchisiniki bo'lsa — o'tib bo'lmaydi.</summary>
    public static bool CanSwitch(AppSettings settings) =>
        settings.ApiKey is { Length: > 0 } && Oylik.Client.SecretProtector.Unprotect(settings.ApiKey) is not null
        && (settings.LocalServerUrl is { Length: > 0 } || settings.ServerUrl is { Length: > 0 });

    public static ServerSettings ServerJson(AppSettings settings, Guid? serverId, string deviceName) =>
        new(settings.LocalServerUrl, settings.ServerUrl,
            settings.ApiKey ?? throw new InvalidOperationException("Kalit yo'q — avval serverga ulaning."),
            settings.InstallationId, settings.ServerId ?? serverId, deviceName);

    /// <summary>Baza fayllarini zaxira papkasiga ko'chiradi (yopilgan bo'lishi shart); papka yo'lini qaytaradi.</summary>
    public static string MoveDatabase(AppPaths paths, DateTimeOffset now)
    {
        SqliteConnection.ClearAllPools();
        var folder = Path.Combine(paths.Backups, $"pre-v2-{now:yyyyMMdd-HHmmss}");
        for (var i = 2; Directory.Exists(folder); i++)
            folder = Path.Combine(paths.Backups, $"pre-v2-{now:yyyyMMdd-HHmmss}-{i}");
        Directory.CreateDirectory(folder);
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var suffix in DatabaseSuffixes)
            {
                var from = paths.Database + suffix;
                if (!File.Exists(from))
                    continue;
                var to = Path.Combine(folder, Path.GetFileName(from));
                File.Move(from, to);
                moved.Add((from, to));
            }
        }
        catch
        {
            // Yarim ko'chirilgan baza qolmasin — ko'chganlarini qaytaramiz
            foreach (var (from, to) in moved)
                File.Move(to, from);
            Directory.Delete(folder); // bo'sh qoldi
            throw;
        }
        return folder;
    }

    /// <summary>Baza → zaxira, so'ng server.json. Baza ko'chmasa — server.json yozilmaydi (istisno chiqadi).</summary>
    public static string Apply(AppPaths paths, ServerSettings serverJson, DateTimeOffset now)
    {
        var folder = MoveDatabase(paths, now);
        serverJson.Write(new ClientHome(paths.Root));
        return folder;
    }
}
