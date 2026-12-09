using Oylik.Core.Domain;

namespace Oylik.Core.Tests;

/// <summary>0.3.5: <see cref="NameMatch"/> — «bir odammi?» (birlashtirish, agent terminal foydalanuvchilari). Ismlar — sintetik.</summary>
public class NameMatchTests
{
    [Theory]
    [InlineData("Ali Valiyev", "ВАЛИЕВ АЛИ")]                 // kirill↔lotin, so'z tartibi, katta harf; «иев» = «iyev»
    [InlineData("Ali Valiyev", "Ali Valiev")]                 // ruscha lotin yozuvi
    [InlineData("  ali   VALIYEV ", "Valiyev\tAli")]          // bo'shliqlar
    [InlineData("O'g'iloy Yo'ldosheva", "Ўғилой Йўлдошева")] // ў, ғ
    [InlineData("O‘g‘iloy", "Oʻgʻiloy")]                     // apostrof turlari
    [InlineData("O`g`iloy", "Oʼgʼiloy")]
    [InlineData("Shoxrux Choriyev", "Шохрух Чориев")]         // sh/ш, ch/ч, x/х
    [InlineData("Yoqubjon Yashinov", "Ёқубжон Яшинов")]       // yo/ё, ya/я, q/қ, j/ж
    [InlineData("Yusuf Hamroyev", "Юсуф Ҳамроев")]            // yu/ю, h/ҳ, «оев» = «oyev»
    [InlineData("Mariya", "Мария")]
    [InlineData("Maria", "Мария")]
    [InlineData("Yelena", "Елена")]
    [InlineData("Elena", "Елена")]
    [InlineData("Ergash", "Эргаш")]
    [InlineData("Ma'ruf", "Маъруф")]                          // tutuq belgisi
    [InlineData("Valiyev A.", "valiyev a")]                   // tinish belgilari
    [InlineData("Sinov-Xodim", "Xodim Sinov")]
    public void Same_person(string a, string b)
    {
        NameMatch.Same(a, b).Should().BeTrue($"«{a}» = «{b}» ({NameMatch.Key(a)} / {NameMatch.Key(b)})");
        NameMatch.Same(b, a).Should().BeTrue("simmetrik");
        NameMatch.Key(a).Should().Be(NameMatch.Key(b));
    }

    [Theory]
    [InlineData("Ali Valiyev", "Vali Aliyev")]       // boshqa odam — so'zlar boshqa
    [InlineData("Ali Valiyev", "Ali Valiyeva")]
    [InlineData("Olim aka", "Olim")]                 // so'z soni boshqa
    [InlineData("Qodirov", "Kodirov")]               // q/k — o'zbekchada boshqa harf
    [InlineData("O'ktam", "Uktam")]                  // o'/u
    [InlineData("G'ulom", "Gulom")]                  // g'/g
    [InlineData("Ali Valiyev", "")]
    [InlineData("", "")]
    [InlineData("...", "—")]                         // faqat belgilar — kalit bo'sh, mos emas
    public void Different_or_empty(string a, string b) =>
        NameMatch.Same(a, b).Should().BeFalse($"«{a}» ≠ «{b}» ({NameMatch.Key(a)} / {NameMatch.Key(b)})");

    [Fact]
    public void Key_is_latin_lowercase_with_sorted_words()
    {
        NameMatch.Key("ВАЛИЕВ  Али").Should().Be("ali valiev");
        NameMatch.Key("Ўғилой").Should().Be("o'g'iloy");
        NameMatch.Key(null).Should().BeEmpty();
        NameMatch.Same(null, null).Should().BeFalse();
    }
}
