using System.Security.Cryptography;
using System.Text;

namespace Oylik.Mobile.Logic;

/// <summary>
/// Telefonning xom doimiy identifikatori — platforma qismi (Android: ANDROID_ID). Olinmasa null.
/// Xom qiymat faqat <see cref="HardwareId.From"/> ga beriladi: logga, sozlamaga, serverga yozilmaydi.
/// </summary>
public interface IDeviceIdSource
{
    string? GetRawId();
}

/// <summary>
/// 0.3.5: <see cref="Oylik.Contracts.PairDeviceRequest.HardwareId"/> — server shu o'rnatmada shu identifikatorli eski faol telefonni uzadi
/// (qayta o'rnatish / qayta bog'lash dublikat yaratmaydi). SHA-256("Oylik.Phone:" + xom.Trim().ToLowerInvariant()) → kichik hex, birinchi
/// <see cref="Length"/> belgi. ALGORITM O'ZGARMAYDI: o'zgarsa yangilangan ilova qayta bog'langanda eski yozuv tanilmay, dublikat qaytadi.
/// </summary>
public static class HardwareId
{
    public const int Length = 32;
    private const string Prefix = "Oylik.Phone:";

    /// <summary>Xom qiymat bo'sh yoki null — null (server hech narsani almashtirmaydi).</summary>
    public static string? From(string? rawId)
    {
        var id = rawId?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(id)) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Prefix + id));
        return Convert.ToHexStringLower(hash)[..Length];
    }

    /// <summary>Manbadan o'qish; manba yo'q yoki xato bersa — null (bog'lash shu sababli to'xtamaydi). Xato matni logga yozilmaydi — faqat turi.</summary>
    public static string? Read(IDeviceIdSource? source)
    {
        if (source is null) return null;
        try
        {
            return From(source.GetRawId());
        }
        catch (Exception ex)
        {
            Diag.Log($"pair: qurilma identifikatori olinmadi ({ex.GetType().Name})");
            return null;
        }
    }
}
