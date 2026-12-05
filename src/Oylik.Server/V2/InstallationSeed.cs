using Oylik.Contracts.V2;
using Domain = Oylik.Core.Domain;

namespace Oylik.Server.V2;

/// <summary>
/// Yangi o'rnatma boshlang'ich ma'lumoti (desktop OylikDbContext HasData bilan bir xil): sozlamalar, «1-tarmoq»/«2-tarmoq»,
/// 3 ta jadval namunasi (Id'lar desktopdagi doimiylar — import-legacy bilan mos) va <c>admin</c> hisobi (bir martalik parol).
/// </summary>
public static class InstallationSeed
{
    public const string AdminLogin = "admin";

    /// <summary>Qo'shadi (SaveChanges chaqiruvchida); qaytaradi — admin paroli (faqat javobda, saqlanmaydi).</summary>
    public static string Add(ServerDb db, Guid installationId, string companyName, DateTimeOffset now)
    {
        db.Settings.Add(new InstallationSettings { InstallationId = installationId, CompanyName = companyName, UpdatedAt = now });

        void Add(object entity)
        {
            db.Add(entity);
            db.SetInstallation(entity, installationId);
        }

        Add(new Domain.Branch { Id = Domain.Branch.DefaultFirstId, Name = Domain.Branch.DefaultName(1), SortOrder = 1 });
        Add(new Domain.Branch { Id = Domain.Branch.DefaultSecondId, Name = Domain.Branch.DefaultName(2), SortOrder = 2 });
        Add(new Domain.WorkSchedule
        {
            Id = Domain.WorkSchedule.SampleDaytimeId, Name = "Kunduzgi 08:00–17:00", Kind = Domain.ScheduleKind.Weekly,
            WeekDays = Domain.WorkSchedule.MondayToSaturday, StartTime = new TimeOnly(8, 0), DurationMinutes = 9 * 60, BreakMinutes = 60, SortOrder = 1,
        });
        Add(new Domain.WorkSchedule
        {
            Id = Domain.WorkSchedule.SampleTwelveHoursId, Name = "12 soat 08:00–20:00", Kind = Domain.ScheduleKind.Cycle,
            CycleWorkDays = 2, CycleOffDays = 2, StartTime = new TimeOnly(8, 0), DurationMinutes = 12 * 60, BreakMinutes = 0, SortOrder = 2,
        });
        Add(new Domain.WorkSchedule
        {
            Id = Domain.WorkSchedule.SampleDailyId, Name = "Sutkalik 08:00–08:00, kun ora", Kind = Domain.ScheduleKind.Cycle,
            CycleWorkDays = 1, CycleOffDays = 1, StartTime = new TimeOnly(8, 0), DurationMinutes = 24 * 60, BreakMinutes = 0, SortOrder = 3,
        });

        var password = PasswordHasher.NewPassword();
        db.Users.Add(NewAdmin(installationId, password, now));
        return password;
    }

    /// <summary><c>admin</c> hisobi (Admin roli) berilgan parol bilan.</summary>
    public static UserAccount NewAdmin(Guid installationId, string password, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        InstallationId = installationId,
        Login = AdminLogin,
        LoginKey = AdminLogin,
        Name = "Administrator",
        Role = UserRole.Admin,
        PasswordHash = PasswordHasher.Hash(password),
        CreatedAt = now,
    };
}
