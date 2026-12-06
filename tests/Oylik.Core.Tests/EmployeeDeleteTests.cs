using Microsoft.Data.Sqlite;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Legacy;

namespace Oylik.Core.Tests;

/// <summary>
/// 5.4 Xodimni o'chirish: tarixli (yopiq oyda qatori, kun / soat / avans, davomat voqeasi) — faqat nofaol; tarixsiz —
/// o'chiriladi, ochiq oylardagi bo'sh qatorlari ham (audit, iz qoladi).
/// </summary>
public sealed class EmployeeDeleteTests : IDisposable
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-delete-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = TestClock.Default();
    private AppPaths Paths => new(_root);

    public EmployeeDeleteTests() => Paths.EnsureCreated();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<PayrollService> OpenAsync()
    {
        var service = new PayrollService(Paths, _clock);
        await service.InitializeAsync(dailyBackup: false);
        return service;
    }

    private static async Task<(PayrollPeriod Period, Employee Employee)> NewInOpenMonthAsync(PayrollService s)
    {
        var oct = await s.CreatePeriodAsync(new MonthKey(2026, 10));
        var emp = await s.CreateEmployeeInRosterAsync("Нодир", 5_000_000, null, null);
        oct.FindLine(emp.Id).Should().NotBeNull("yangi xodim ochiq oyga avtomatik qator oladi");
        return (oct, emp);
    }

    private static async Task ShouldBeBlockedAsync(PayrollService s, Employee emp)
    {
        s.HasHistory(emp).Should().BeTrue();
        var act = () => s.DeleteEmployeeAsync(emp);
        (await act.Should().ThrowAsync<DomainException>()).Which.Error.Should().Be(DomainError.EmployeeHasHistory);
        s.Employees.Should().Contain(emp, "faqat nofaol qilish mumkin");
    }

    [Fact]
    public async Task Employee_with_only_an_empty_open_month_line_is_deleted_together_with_the_line()
    {
        Guid id, lineId;
        using (var s = await OpenAsync())
        {
            var (oct, emp) = await NewInOpenMonthAsync(s);
            id = emp.Id;
            lineId = oct.FindLine(emp.Id)!.Id;
            s.HasHistory(emp).Should().BeFalse("bo'sh ochiq oy qatori — tarix emas");

            await s.DeleteEmployeeAsync(emp);

            s.Employees.Should().NotContain(e => e.Id == id);
            oct.FindLine(id).Should().BeNull();
            (await s.GetEmployeeTombstonesAsync()).Should().ContainSingle(t => t.Id == id && t.FullName == "Нодир");
            (await s.GetAuditAsync(lineId)).Should().Contain(a => a.Field == "Removed");
            (await s.GetAuditAsync(id)).Should().Contain(a => a.Field == "Deleted");
        }

        using var reopened = await OpenAsync();
        reopened.Employees.Should().NotContain(e => e.Id == id);
        reopened.Periods.Single().FindLine(id).Should().BeNull();
    }

    [Fact]
    public async Task Days_worked_is_history()
    {
        using var s = await OpenAsync();
        var (oct, emp) = await NewInOpenMonthAsync(s);
        await s.SetDaysWorkedAsync(oct, oct.FindLine(emp.Id)!, 3);
        await ShouldBeBlockedAsync(s, emp);
        oct.FindLine(emp.Id).Should().NotBeNull();
    }

    [Fact]
    public async Task Advance_is_history()
    {
        using var s = await OpenAsync();
        var (oct, emp) = await NewInOpenMonthAsync(s);
        await s.AddAdvanceAsync(oct, oct.FindLine(emp.Id)!, new DateOnly(2026, 10, 5), 300_000, null);
        await ShouldBeBlockedAsync(s, emp);
    }

    [Fact]
    public async Task Line_in_a_closed_month_is_history_even_if_empty()
    {
        using var s = await OpenAsync();
        var (oct, emp) = await NewInOpenMonthAsync(s);
        await s.ClosePeriodAsync(oct);
        await ShouldBeBlockedAsync(s, emp);
    }

    [Fact]
    public async Task Attendance_event_is_history()
    {
        using var s = await OpenAsync();
        var (_, emp) = await NewInOpenMonthAsync(s);
        await s.AddManualEventAsync(emp, AttendanceEventType.In, new DateTimeOffset(2026, 10, 9, 8, 0, 0, Uz), null);
        await ShouldBeBlockedAsync(s, emp);
    }

    [Fact]
    public async Task Employee_without_any_line_is_deleted()
    {
        using var s = await OpenAsync();
        var emp = await s.CreateEmployeeAsync("Санжар", 5_000_000, null, null);
        s.HasHistory(emp).Should().BeFalse();
        await s.DeleteEmployeeAsync(emp);
        s.Employees.Should().NotContain(emp);
    }
}
