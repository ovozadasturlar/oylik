using Microsoft.EntityFrameworkCore;

namespace Oylik.Server;

/// <summary>
/// Terminal qurilmalari (Devices jadvalida, telefon emas: TokenHash — <see cref="TokenPrefix"/> bilan, hech qanday Bearer token
/// unga mos kelmaydi). DeviceId'ni agent beradi (holat xabarida yoki v1 voqeada) — server Id formulasini bilmaydi.
/// Nomi — <see cref="Terminal.Name"/> (eshik nomi) dan; desktop Davomat ekranida manba nomi shu bo'ladi, voqea «Qo'lda» emas.
/// </summary>
public static class TerminalDevices
{
    /// <summary>Telefon token xeshi (SHA-256 hex) hech qachon ':' saqlamaydi — terminal qatori bilan to'qnashmaydi.</summary>
    public const string TokenPrefix = "terminal:";

    public const string DefaultName = "Terminal";

    public static bool IsTerminal(Device d) => d.TokenHash.StartsWith(TokenPrefix, StringComparison.Ordinal);

    /// <summary>O'rnatma bilan — bir terminal ikki o'rnatmada bo'lsa ham TokenHash (unique) to'qnashmaydi.</summary>
    public static string TokenHashOf(Guid installationId, Guid deviceId) => $"{TokenPrefix}{installationId:N}:{deviceId:N}";

    /// <summary>
    /// DeviceId'lar uchun terminal qatorlari: yo'q bo'lsa yaratiladi, bor bo'lsa LastSeenAt va nom (Terminals.Name) yangilanadi.
    /// Qaytaradi: voqeaga yozish mumkin bo'lgan Id'lar (shu o'rnatmadagi telefon Id'si — rad, null yoziladi; boshqa o'rnatmadagi bir xil Id — ta'sir qilmaydi)
    /// va ro'yxat o'zgardimi (Nudge(Devices) uchun).
    /// </summary>
    public static async Task<(HashSet<Guid> Allowed, bool Changed)> EnsureAsync(
        ServerDb db, Guid installationId, IEnumerable<Guid> deviceIds, DateTimeOffset now)
    {
        var ids = deviceIds.Where(id => id != Guid.Empty).Distinct().ToList();
        var allowed = new HashSet<Guid>();
        if (ids.Count == 0)
            return (allowed, false);

        var existing = await db.Devices.Where(d => d.InstallationId == installationId && ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id);
        var names = await db.Terminals.AsNoTracking()
            .Where(t => t.InstallationId == installationId && t.DeviceId != null && ids.Contains(t.DeviceId.Value))
            .ToDictionaryAsync(t => t.DeviceId!.Value, t => t.Name);
        var changed = false;
        foreach (var id in ids)
        {
            var name = names.GetValueOrDefault(id);
            if (existing.TryGetValue(id, out var device))
            {
                if (!IsTerminal(device))
                    continue; // shu o'rnatmaning telefoni — agent unga voqea yoza olmaydi
                device.LastSeenAt = now;
                if (name is not null && device.Name != name)
                {
                    device.Name = name;
                    changed = true;
                }
                allowed.Add(id);
                continue;
            }
            db.Devices.Add(new Device
            {
                Id = id,
                InstallationId = installationId,
                Name = name ?? DefaultName,
                TokenHash = TokenHashOf(installationId, id),
                PairedAt = now,
                LastSeenAt = now,
            });
            allowed.Add(id);
            changed = true;
        }
        return (allowed, changed);
    }

    /// <summary>Terminal nomi o'zgarsa — Devices qatori ham (ikki joyda turmaydi).</summary>
    public static async Task<bool> RenameAsync(ServerDb db, Guid installationId, Guid deviceId, string name)
    {
        var device = db.Devices.Local.FirstOrDefault(d => d.InstallationId == installationId && d.Id == deviceId) // shu so'rovda yaratilgan
                     ?? await db.Devices.FirstOrDefaultAsync(d => d.InstallationId == installationId && d.Id == deviceId);
        if (device is null || !IsTerminal(device) || device.Name == name)
            return false;
        device.Name = name;
        return true;
    }
}
