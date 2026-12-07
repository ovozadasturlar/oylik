using Microsoft.EntityFrameworkCore;

namespace Oylik.Server;

/// <summary>
/// 6.1: server kimligi — bazada bitta qator. Ishga tushishda bo'sh bo'lsa bir marta yaratiladi (seed'ga yozilmaydi, kalitdan
/// hosil qilinmaydi): zaxiradan tiklangan yoki ko'chirilgan baza — o'sha server.
/// </summary>
public sealed class ServerIdentity
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;
    public Guid ServerId { get; set; }

    /// <summary>
    /// B4 (4b-B): texnik xizmat rejimi yoqilgan payt; null — o'chiq. Faqat server operatori (<c>admin maintenance on|off</c>) yozadi;
    /// server uni <see cref="MaintenanceMode"/> orqali bir necha soniyada o'qiydi (konteyner qayta ishga tushmaydi).
    /// </summary>
    public DateTimeOffset? MaintenanceSince { get; set; }
}

/// <summary>Anonim /api/health uchun: server ID (bazadan, ishga tushishda o'qiladi) va LAN porti (`Server:LanPort`).</summary>
public sealed class ServerInfo
{
    public Guid ServerId { get; private set; }

    /// <summary>Bazadagi ID'ni o'qiydi; yo'q bo'lsa bir marta yaratadi.</summary>
    public async Task LoadAsync(ServerDb db)
    {
        var row = await db.ServerIdentities.FirstOrDefaultAsync(x => x.Id == ServerIdentity.SingletonId);
        if (row is null)
        {
            row = new ServerIdentity { ServerId = Guid.NewGuid() };
            db.ServerIdentities.Add(row);
            await db.SaveChangesAsync();
        }
        ServerId = row.ServerId;
    }
}

/// <summary>`Server` bo'limi (env `Server__LanPort`): compose ports bilan bir xil port — klient LAN qidiruvi shu portda.</summary>
public sealed class ServerHostOptions
{
    public int? LanPort { get; set; }
}
