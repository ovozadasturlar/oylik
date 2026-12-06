namespace Oylik.Data;

/// <summary>Bosqich 3: serverdan kelgan xodim (pul ma'lumotisiz). <see cref="TabelNo"/> null — server bilmaydi (eski mijoz).
/// B2.8c: eski desktop xizmati Oylik.Legacy'ga ko'chdi; record ServerClient.FromServer uchun Data'da qoladi.</summary>
public sealed record RemoteEmployee(Guid Id, string FullName, string? Note, bool IsActive, int? TabelNo, DateTimeOffset UpdatedAt);
