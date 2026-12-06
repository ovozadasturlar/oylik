using System.Globalization;

namespace Oylik.Core.Domain;

/// <summary>Ism bo'yicha madaniy saralash: ru-RU, katta-kichik harf farqsiz (kirill/lotin aralash).</summary>
public static class NameComparer
{
    public static StringComparer Instance { get; } = Create(() => CultureInfo.GetCultureInfo("ru-RU"));

    /// <summary>
    /// ru-RU topilmasa (globalization-invariant rejim — ICU'siz konteyner) yiqilmaydi: invariant, harf farqsiz taqqoslash
    /// (tartib kod nuqtasi bo'yicha — kirill alifbosi asosan saqlanadi). Server tasviri ICU bilan ishlaydi (ArchitectureTests).
    /// </summary>
    public static StringComparer Create(Func<CultureInfo> culture)
    {
        try
        {
            return StringComparer.Create(culture(), ignoreCase: true);
        }
        catch (CultureNotFoundException)
        {
            return StringComparer.Create(CultureInfo.InvariantCulture, ignoreCase: true);
        }
    }
}
