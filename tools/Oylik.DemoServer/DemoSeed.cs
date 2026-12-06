using System.Net.Http.Json;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Client.Excel;

namespace Oylik.DemoServer;

/// <summary>
/// B2.1: demo ma'lumot v2 API orqali (desktop qanday yozsa — shunday): <c>docs/sample.xlsx</c> (sintetik ismlar) Iyulga import,
/// Iyul–Sentyabr kunlar/avanslar/qarzdorlar bilan yopiladi, Oktabr ochiq (A9 uchun qo'lda kelish-ketish voqealari), ikki tarmoq.
/// </summary>
public sealed class DemoSeed(HttpClient http, string apiKey, string token)
{
    private static readonly TimeSpan Zone = TimeSpan.FromHours(5);

    public async Task RunAsync(string xlsx)
    {
        var settings = await Send<SettingsDto>(HttpMethod.Get, ApiV2.Routes.Settings);
        var preview = ExcelImporter.Read(xlsx, settings.DaysInMonth);
        var rnd = new Random(2026);

        var first = await Send<BranchDto>(HttpMethod.Post, ApiV2.Routes.Branches, new CreateBranchRequest("Bosh ofis"));
        var second = await Send<BranchDto>(HttpMethod.Post, ApiV2.Routes.Branches, new CreateBranchRequest("Ombor"));

        // Iyul: Excel'dan (Oklad bo'sh — tasodifiy oklad, stavka hisoblanadi; har 3-xodim — 2-tarmoq, oxirgi ikkitasi tarmoqsiz)
        var rows = preview.Rows.Select((r, i) =>
        {
            var salary = r.MonthlySalary > 0 ? r.MonthlySalary : rnd.Next(8, 17) * 500_000L;
            var daily = r.DailyRateIsManual ? r.DailyRate : PayrollMath.DailyRate(salary, settings.DaysInMonth);
            var branch = i >= preview.Rows.Count - 2 ? null : i % 3 == 2 ? second.Name : first.Name;
            return new ImportRowDto(r.FullName.Trim(), salary, daily, 0, BranchName: branch);
        }).ToList();
        await Send<ImportResponse>(HttpMethod.Post, ApiV2.Routes.Import, new ImportRequest(2026, 7, rows));

        foreach (var (month, full) in new (int, decimal)[] { (7, 27), (8, 26), (9, 26) })
        {
            var period = await PeriodAsync(2026, month);
            var page = await Send<PayrollPageDto>(HttpMethod.Get, ApiV2.Routes.Period(period.Id));
            foreach (var line in page.Lines)
            {
                decimal days = line.FullName == "Ошпаз" ? Math.Round(full / 2)
                    : rnd.Next(10) switch { 0 => full - 4, 1 => full - 2, 2 => full - 1.5m, 3 => full - 1, _ => full };
                await PatchAsync(period.Id, line, new UpdateLineRequest(DaysWorked: days));
                if (rnd.Next(3) == 0)
                    await AdvanceAsync(period.Id, line.EmployeeId, new DateOnly(2026, month, 15), rnd.Next(1, 5) * 250_000, null);
            }
            if (month == 8)
                await DebtorAsync(period.Id, "Жамшид", 6, 2_000_000, "Ta'mirlash uchun", month);
            if (month == 9)
                await DebtorAsync(period.Id, "Гайрат", 9, 2_500_000, "Davolanish", month);
            await Send<ClosePeriodResponse>(HttpMethod.Post, ApiV2.Routes.ClosePeriod(period.Id), new ClosePeriodRequest(Force: true));
        }

        // Oktabr: ochiq, 9-oktabrgacha; bir qismida davomat (qo'lda voqealar) — A9 ustuni ko'rinadi
        var oct = await PeriodAsync(2026, 10);
        var octPage = await Send<PayrollPageDto>(HttpMethod.Get, ApiV2.Routes.Period(oct.Id));
        decimal[] octDays = [8, 8, 8, 7, 8, 6, 8, 7.5m, 8, 0];
        var workDays = Enumerable.Range(1, 10).Select(d => new DateOnly(2026, 10, d)).Where(d => d.DayOfWeek != DayOfWeek.Sunday).Take(8).ToList();
        for (int i = 0; i < octPage.Lines.Count; i++)
        {
            var line = octPage.Lines[i];
            await PatchAsync(oct.Id, line, new UpdateLineRequest(DaysWorked: octDays[rnd.Next(octDays.Length)]));
            if (rnd.Next(4) == 0)
                await AdvanceAsync(oct.Id, line.EmployeeId, new DateOnly(2026, 10, 5), rnd.Next(1, 3) * 500_000, null);
            if (i % 2 == 0 && i < 24)
                foreach (var day in workDays.Take(8 - i % 3))
                {
                    await EventAsync(line.EmployeeId, AttendanceType.In, day, new TimeOnly(8, rnd.Next(0, 20)));
                    await EventAsync(line.EmployeeId, AttendanceType.Out, day, new TimeOnly(18, rnd.Next(0, 30)));
                }
        }

        // B2.3 Davomat: bitta jadvalli xodim (H12 ranglari, «kech»), bitta tasdiqlanmagan Keldi, bugun ichkaridagilar
        var lines = octPage.Lines.ToList();
        var scheduled = lines[3];
        var employees = await Send<List<EmployeeV2Dto>>(HttpMethod.Get, ApiV2.Routes.Employees);
        var card = employees.First(e => e.Id == scheduled.EmployeeId);
        card = await Send<EmployeeV2Dto>(HttpMethod.Patch, ApiV2.Routes.Employee(card.Id), new UpdateEmployeeRequest(CalcMode: Contracts.V2.CalcMode.Schedule, RowVersion: card.RowVersion));
        var daytime = (await Send<List<ScheduleDto>>(HttpMethod.Get, ApiV2.Routes.Schedules)).First(x => x.Kind == Contracts.V2.ScheduleKind.Weekly);
        await Send<EmployeeV2Dto>(HttpMethod.Put, ApiV2.Routes.EmployeeSchedule(card.Id), new AssignScheduleRequest(daytime.Id, new DateOnly(2026, 10, 1)));
        foreach (var day in workDays.Take(7))
        {
            await EventAsync(card.Id, AttendanceType.In, day, new TimeOnly(8, day.Day % 3 == 0 ? 25 : 2));
            await EventAsync(card.Id, AttendanceType.Out, day, new TimeOnly(day.Day == 6 ? 13 : 17, 5));
        }
        await EventAsync(lines[1].EmployeeId, AttendanceType.In, new DateOnly(2026, 10, 9), new TimeOnly(8, 4)); // Ketdi yo'q — «Tasdiqlash kerak»
        var asOf = (await Send<TodayDto>(HttpMethod.Get, ApiV2.Routes.AttendanceToday)).AsOf.ToOffset(Zone); // server soati (--now)
        var today = DateOnly.FromDateTime(asOf.DateTime);
        if (today == new DateOnly(2026, 10, 13) && asOf.Hour >= 8)
            foreach (var l in lines.Skip(5).Take(6))
                await EventAsync(l.EmployeeId, AttendanceType.In, today, new TimeOnly(7, 40 + rnd.Next(0, 19)));
    }

    private async Task<PeriodDto> PeriodAsync(int year, int month)
    {
        var periods = await Send<List<PeriodDto>>(HttpMethod.Get, ApiV2.Routes.Periods);
        return periods.FirstOrDefault(p => p.Year == year && p.Month == month)
               ?? await Send<PeriodDto>(HttpMethod.Post, ApiV2.Routes.Periods, new CreatePeriodRequest(year, month));
    }

    private async Task DebtorAsync(Guid periodId, string name, decimal days, long advance, string note, int month)
    {
        var page = await Send<PayrollPageDto>(HttpMethod.Get, ApiV2.Routes.Period(periodId));
        var line = page.Lines.First(l => l.FullName == name);
        await PatchAsync(periodId, line, new UpdateLineRequest(DaysWorked: days));
        await AdvanceAsync(periodId, line.EmployeeId, new DateOnly(2026, month, 20), advance, note);
    }

    /// <summary>RowVersion — har yozuvdan oldin yangisi (avans ham qatorni o'zgartiradi).</summary>
    private async Task PatchAsync(Guid periodId, PayrollLineDto line, UpdateLineRequest req)
    {
        var page = await Send<PayrollPageDto>(HttpMethod.Get, ApiV2.Routes.Period(periodId));
        var current = page.Lines.First(l => l.EmployeeId == line.EmployeeId);
        await Send<LineUpdateResponse>(HttpMethod.Patch, ApiV2.Routes.Line(periodId, line.EmployeeId), req with { RowVersion = current.RowVersion });
    }

    private Task AdvanceAsync(Guid periodId, Guid employeeId, DateOnly date, long amount, string? note) =>
        Send<AdvanceDto>(HttpMethod.Post, ApiV2.Routes.PeriodAdvances(periodId), new CreateAdvanceRequest(employeeId, date, amount, note));

    private Task EventAsync(Guid employeeId, AttendanceType type, DateOnly day, TimeOnly time) =>
        Send<object>(HttpMethod.Post, ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(employeeId, type, new DateTimeOffset(day.ToDateTime(time), Zone), "Demo"));

    private async Task<T> Send<T>(HttpMethod method, string path, object? body = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = JsonContent.Create(body, body.GetType(), options: Api.Json);
        req.Headers.Add(Api.ApiKeyHeader, apiKey);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(req);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"{method} {path}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        if (typeof(T) == typeof(object))
            return default!;
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
    }
}
