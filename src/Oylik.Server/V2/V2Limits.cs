using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// B4 (2e): kirish chegaralari — Core'ga (va bazaga) yetmasdan, commit'dan OLDIN. Oshsa <see cref="Domain.DomainException"/> →
/// 400 VALIDATION, Detail = DomainError nomi (desktop o'z tilida ko'rsatadi). Chegaralar ichida hisob (Jami, qoldiq, oy xulosasi)
/// <c>long</c>dan oshmaydi: 10 mlrd × 31 kun ≈ 3·10¹¹; shunga qaramay oshib ketsa — <see cref="OverflowException"/> ham 400 (500 emas).
/// </summary>
public static class V2Limits
{
    public static bool IsMoney(long value) => value is >= 0 and <= ApiV2.MaxMoney;

    public static bool IsCoefficient(decimal value) => value is >= 0 and <= ApiV2.MaxOvertimeCoefficient;

    /// <summary>Oklad, stavka, avans, soatlik stavka: 0..<see cref="ApiV2.MaxMoney"/>.</summary>
    public static void Money(long? value, string field)
    {
        if (value is { } v && !IsMoney(v))
            throw new Domain.DomainException(Domain.DomainError.InvalidAmount,
                $"{field}: 0 dan {Domain.NumberText.Money(ApiV2.MaxMoney)} so'mgacha bo'lsin.");
    }

    /// <summary>Hisob arifmetikasi oshib ketdi (chegaralar ichida bo'lmaydi) — so'rov rad etiladi, saqlanmaydi.</summary>
    public static IResult Overflow() =>
        V2Results.Problem(StatusCodes.Status400BadRequest, ProblemCodes.Validation, "Summa juda katta — hisob chegaradan oshdi.",
            nameof(Domain.DomainError.InvalidAmount));
}
