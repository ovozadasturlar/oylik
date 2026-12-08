using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Oylik.Core;

/// <summary>
/// 0.3.4: kompyuterning doimiy identifikatori — JOIN'da serverga yuboriladi (<c>JoinInstallationRequest.MachineId</c>): server shu
/// o'rnatmada shu turdagi (desktop/agent) shu identifikatorli eski faol kalitni bekor qiladi, qayta ulanish dublikat yaratmaydi.
/// Manba — Windows <c>MachineGuid</c> (HKLM\SOFTWARE\Microsoft\Cryptography): SHA-256("Oylik.Machine:" + guid, kichik harf) → kichik hex,
/// 32 belgi. Desktop (<c>perUser</c>) — guid + "|" + joriy Windows foydalanuvchisi SID'i: desktop kaliti har Windows hisobida alohida
/// (server.json, DPAPI), bitta PC'dagi ikki hisob bir-birini bekor qilmaydi; bitta hisobdagi ikki home (OYLIK_HOME) — bitta kompyuter.
/// Agent — faqat guid (bitta kompyuter — bitta agent). Xom GUID va SID hech qayerga chiqmaydi (serverga ham, logga ham).
/// </summary>
public static class MachineIdentity
{
    public const int Length = 32;
    private const string Salt = "Oylik.Machine:";

    /// <summary>
    /// Qiymat manbai (argument — perUser). Ishlab chiqarishda — <see cref="Read"/>. Testlar bitta jarayonda bir nechta «kompyuter»ni
    /// taqlid qiladi — ular o'z manbaini qo'yadi (masalan null: kalitlar nom bo'yicha moslanadi).
    /// </summary>
    internal static Func<bool, string?> Source { get; set; } = Read;

    private static readonly AsyncLocal<Func<bool, string?>?> Scoped = new();

    /// <summary>
    /// 32 belgili kichik hex; Windows emas yoki o'qib bo'lmadi — null. <paramref name="perUser"/> — desktop: Windows foydalanuvchisiga
    /// ham bog'langan (SID o'qilmasa — null, mashina identifikatori emas: ikki hisob bir-birini bekor qilmasin).
    /// </summary>
    public static string? Get(bool perUser = false) => (Scoped.Value ?? Source)(perUser);

    /// <summary>
    /// Testlar uchun: faqat joriy async oqimda boshqa manba (parallel testlarning umumiy <see cref="Source"/>iga tegmaydi). Dispose — qaytaradi.
    /// </summary>
    internal static IDisposable Use(Func<bool, string?> source)
    {
        var previous = Scoped.Value;
        Scoped.Value = source;
        return new Restore(previous);
    }

    private sealed class Restore(Func<bool, string?>? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }

    internal static string? Read(bool perUser)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            // 32-bitli jarayonda ham 64-bitli ko'rinish: MachineGuid WOW6432Node'da yo'q
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            var guid = key?.GetValue("MachineGuid") as string;
            if (!perUser)
                return FromMachineGuid(guid);
            using var user = WindowsIdentity.GetCurrent();
            return user.User?.Value is { Length: > 0 } sid ? FromMachineGuid(guid, sid) : null;
        }
        catch (Exception)
        {
            return null; // ruxsat yo'q, reyestr buzilgan — kalit nom bo'yicha moslanadi
        }
    }

    /// <param name="userSid">null — mashina identifikatori (agent); berilsa — shu Windows foydalanuvchisi (desktop), bo'sh — null.</param>
    internal static string? FromMachineGuid(string? machineGuid, string? userSid = null)
    {
        if (string.IsNullOrWhiteSpace(machineGuid))
            return null;
        var source = Salt + machineGuid.Trim().ToLowerInvariant();
        if (userSid is not null)
        {
            if (string.IsNullOrWhiteSpace(userSid))
                return null;
            source += "|" + userSid.Trim().ToUpperInvariant();
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return Convert.ToHexStringLower(hash)[..Length];
    }
}
