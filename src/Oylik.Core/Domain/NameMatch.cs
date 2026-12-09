using System.Text;
using System.Text.RegularExpressions;

namespace Oylik.Core.Domain;

/// <summary>
/// 0.3.5: odam ismini solishtirish — «bir odammi?» (o'rnatmalarni birlashtirish, agent terminal foydalanuvchilari). Farq qilmaydi:
/// katta-kichik harf, bo'shliq va tinish belgilari, apostrof turlari (' ‘ ’ ʻ ʼ ` ´), o'zbek kirill ↔ lotin (1995 alifbosi) va so'z tartibi.
/// Kirill↔lotin imlosidagi ikki noaniqlik bir xil sanaladi: unli va so'z boshidagi «ye»/«e» hamda unli oldidagi «iy»/«i»
/// (Валиев = Valiyev = Valiev, Мария = Mariya = Maria, Елена = Yelena = Elena). O'zbek harflarining o'zi (q/k, x/h, o'/u, g'/g) —
/// boshqa harf, mos emas. Kalit — lotin, kichik harf, so'zlar ordinal tartibda bitta bo'shliq bilan.
/// </summary>
public static partial class NameMatch
{
    /// <summary>Ikkala ism bir odamniki (kalitlari teng va bo'sh emas).</summary>
    public static bool Same(string? a, string? b)
    {
        var key = Key(a);
        return key.Length > 0 && key == Key(b);
    }

    /// <summary>Solishtirish kaliti; bo'sh yoki faqat belgilardan iborat ism — "".</summary>
    public static string Key(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";
        var latin = new StringBuilder(name.Length + 8);
        foreach (var c in name.ToLowerInvariant())
            latin.Append(ToLatin(c));
        var words = NonLetters().Split(latin.ToString())
            .Select(Normalize)
            .Where(w => w.Length > 0)
            .Order(StringComparer.Ordinal);
        return string.Join(' ', words);
    }

    private static string Normalize(string word)
    {
        word = word.Trim('\'');
        word = IyBeforeVowel().Replace(word, "i");
        return YeAfterVowel().Replace(word, "e");
    }

    /// <summary>Kichik harf → o'zbek lotin (1995); apostrof turlari — bitta «'»; ruscha harflar — yaqin o'zbekcha.</summary>
    private static string ToLatin(char c) => c switch
    {
        'а' => "a", 'б' => "b", 'в' => "v", 'г' => "g", 'д' => "d", 'е' => "e", 'ё' => "yo", 'ж' => "j", 'з' => "z", 'и' => "i",
        'й' => "y", 'к' => "k", 'л' => "l", 'м' => "m", 'н' => "n", 'о' => "o", 'п' => "p", 'р' => "r", 'с' => "s", 'т' => "t",
        'у' => "u", 'ф' => "f", 'х' => "x", 'ц' => "ts", 'ч' => "ch", 'ш' => "sh", 'щ' => "sh", 'ъ' => "'", 'ы' => "i", 'ь' => "",
        'э' => "e", 'ю' => "yu", 'я' => "ya", 'ў' => "o'", 'қ' => "q", 'ғ' => "g'", 'ҳ' => "h",
        '\'' or '‘' or '’' or 'ʻ' or 'ʼ' or '`' or '´' => "'",
        _ => c.ToString(),
    };

    [GeneratedRegex(@"[^\p{L}\p{N}']+")]
    private static partial Regex NonLetters();

    /// <summary>«iy» + unli → «i» + unli (Valiyev → valiev; Мария → mariya → maria).</summary>
    [GeneratedRegex(@"iy(?=[aeou])")]
    private static partial Regex IyBeforeVowel();

    /// <summary>So'z boshida, unli yoki tutuqdan keyin «ye» → «e» (kirill «е» doim «e» bo'ladi).</summary>
    [GeneratedRegex(@"(?<=^|[aeiou'])ye")]
    private static partial Regex YeAfterVowel();
}
