using System.Net;
using System.Net.Http.Json;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// 0.3.5 (foydalanuvchi qarori, 2026-12-09): Tasdiqlash ro'yxati — har juftsiz voqea uchun oraliq (butun daqiqa, ikkala chegara kiradi) va
/// oraliq ichidagi taklif; <see cref="CreateManualEventRequest.ResolvesEventId"/> bilan faqat oraliqdagi vaqt yoziladi. Qoidalar (A1–A12) o'zgarmaydi:
/// oraliqdagi har vaqt shu voqea bilan juftlashadi — taklif bilan qo'shish yangi juftsiz voqea yaratmaydi (aylanish yo'q).
/// </summary>
public sealed class PendingWindowTests : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private readonly TestServer _server = new();
    private HttpClient _admin = null!;
    private string _apiKey = "";
    private string _password = "";

    private static DateTimeOffset At(int day, int hour, int minute, int second = 0) => new(2026, 11, day, hour, minute, second, Uz);

    public async Task InitializeAsync()
    {
        _server.Clock.Now = At(17, 20, 0); // 17.11 seshanba kechqurun — 16.11 voqealari 16 soatdan o'tgan
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        (_admin, _) = await _server.LoginV2Async(_apiKey, "admin", _password);
    }

    public Task DisposeAsync()
    {
        _server.Dispose();
        return Task.CompletedTask;
    }

    private static async Task<T> Ok<T>(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<T>(Api.Json))!;
    }

    private static async Task<ProblemDto> ProblemAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());
        var problem = (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!;
        problem.Code.Should().Be(code);
        return problem;
    }

    private async Task<Guid> EmployeeAsync(string name, CalcMode mode = CalcMode.Daily) =>
        (await Ok<EmployeeV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest(name, CalcMode: mode, MonthlySalary: 6_000_000), Api.Json))).Id;

    private async Task<EventV2Dto> EventAsync(Guid employee, AttendanceType type, DateTimeOffset at) =>
        await Ok<EventV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(employee, type, at, "terminal"), Api.Json));

    private Task<HttpResponseMessage> ResolveAsync(PendingEventDto pending, DateTimeOffset at, Guid? id = null) =>
        _admin.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents, new CreateManualEventRequest(pending.EmployeeId,
            pending.Kind == PendingKind.OpenNoOut ? AttendanceType.Out : AttendanceType.In, at, "Tasdiqlash ro'yxatidan", id ?? Guid.NewGuid(), pending.Event.Id), Api.Json);

    private async Task<List<PendingEventDto>> PendingAsync(Guid employee) =>
        (await _admin.GetFromJsonAsync<List<PendingEventDto>>(ApiV2.Routes.AttendancePending, Api.Json))!.Where(p => p.EmployeeId == employee)
            .OrderBy(p => p.Event.OccurredAt).ToList();

    private async Task<int> EventCountAsync(Guid employee, int day) =>
        (await _admin.GetFromJsonAsync<DayDetailDto>($"{ApiV2.Routes.AttendanceDay}?employeeId={employee}&date=2026-11-{day:00}", Api.Json))!.Events
            .Count(e => !e.IsVoided);

    private static (DateTimeOffset?, DateTimeOffset?, DateTimeOffset?) Window(PendingEventDto p) => (p.WindowStart, p.WindowEnd, p.SuggestedAt);

    /// <summary>
    /// 5000-serverdagi haqiqiy ketma-ketlik (16.11): eski desktop doim 18:00/08:00 taklif qilardi — yetim Ketdi 14:37 uchun Keldi 08:00 hech narsani
    /// yopmasdi va yangi juftsiz voqea yaratardi (cheksiz aylanish). Endi har biri o'z oralig'ida yopiladi, yangi issue paydo bo'lmaydi.
    /// </summary>
    [Fact]
    public async Task Real_sequence_from_16_11_gets_windows_and_every_resolution_closes_its_issue()
    {
        var employee = await EmployeeAsync("Sinov Qorovul");
        foreach (var (type, at) in new[]
                 {
                     (AttendanceType.In, At(16, 7, 47, 49)), (AttendanceType.In, At(16, 7, 52, 50)), (AttendanceType.Out, At(16, 7, 53, 38)),
                     (AttendanceType.In, At(16, 8, 32, 58)), (AttendanceType.In, At(16, 9, 55, 55)), (AttendanceType.In, At(16, 11, 14, 11)),
                     (AttendanceType.Out, At(16, 11, 15, 20)), (AttendanceType.Out, At(16, 14, 37, 36)),
                 })
            await EventAsync(employee, type, at);

        var pending = await PendingAsync(employee);
        pending.Select(p => (p.Kind, p.Event.OccurredAt)).Should().Equal(
            (PendingKind.OpenNoOut, At(16, 7, 47, 49)), (PendingKind.OpenNoOut, At(16, 8, 32, 58)), (PendingKind.OpenNoOut, At(16, 9, 55, 55)),
            (PendingKind.OrphanOut, At(16, 14, 37, 36)));
        pending.Select(Window).Should().Equal(
            (At(16, 7, 48), At(16, 7, 52), null),   // keyingi Keldi 07:52:50 dan oldin
            (At(16, 8, 33), At(16, 9, 55), null),
            (At(16, 9, 56), At(16, 11, 14), null),
            (At(16, 11, 16), At(16, 14, 37), null)); // oldingi Ketdi 11:15:20 dan keyin; 08:00 oraliqda emas — taklif yo'q
        pending.Should().OnlyContain(p => p.WindowStart!.Value.Offset == Uz, "o'rnatma vaqtida");

        // Eski taklif (Keldi 08:00) — endi rad etiladi, voqea yozilmaydi
        var orphan = pending[3];
        var outside = await ProblemAsync(await ResolveAsync(orphan, At(16, 8, 0)), HttpStatusCode.BadRequest, ProblemCodes.OutsideWindow);
        outside.Title.Should().Contain("11:16 – 14:37");
        await ProblemAsync(await ResolveAsync(orphan, At(16, 14, 38)), HttpStatusCode.BadRequest, ProblemCodes.OutsideWindow);
        await ProblemAsync(await ResolveAsync(orphan, At(16, 11, 15)), HttpStatusCode.BadRequest, ProblemCodes.OutsideWindow);
        (await EventCountAsync(employee, 16)).Should().Be(8, "oraliqdan tashqari — yozilmaydi");

        // Har birini oraliq chegarasida (ikkala chegara kiradi) yopamiz — o'sha issue yo'qoladi, yangisi paydo bo'lmaydi
        var times = new[] { At(16, 7, 52), At(16, 8, 33), At(16, 11, 14), At(16, 11, 16) };
        for (var i = 0; i < pending.Count; i++)
        {
            await Ok<EventV2Dto>(await ResolveAsync(pending[i], times[i]));
            (await PendingAsync(employee)).Select(p => p.Event.Id).Should().Equal(pending.Skip(i + 1).Select(p => p.Event.Id),
                "faqat yopilgan issue yo'qoladi — yangi juftsiz voqea yo'q");
        }
        (await EventCountAsync(employee, 16)).Should().Be(12);
    }

    [Fact]
    public async Task Resolved_twice_is_409_and_the_same_request_id_returns_the_first_result()
    {
        var employee = await EmployeeAsync("Sinov Xodim");
        await EventAsync(employee, AttendanceType.In, At(16, 8, 0));
        var pending = (await PendingAsync(employee)).Single();
        Window(pending).Should().Be((At(16, 8, 1), At(17, 0, 0), At(16, 18, 0)), "keyingi voqea yo'q — 16 soat; taklif 18:00");

        var id = Guid.NewGuid();
        var first = await Ok<EventV2Dto>(await ResolveAsync(pending, pending.SuggestedAt!.Value, id));
        (await PendingAsync(employee)).Should().BeEmpty();
        (await Ok<EventV2Dto>(await ResolveAsync(pending, pending.SuggestedAt!.Value, id))).Id.Should().Be(first.Id, "takror Id — avvalgi natija");
        await ProblemAsync(await ResolveAsync(pending, At(16, 17, 0)), HttpStatusCode.Conflict, ProblemCodes.AlreadyResolved);
        (await EventCountAsync(employee, 16)).Should().Be(2);

        // Bekor qilingan voqea ham — hal bo'lgan; boshqa xodimning voqeasi va noto'g'ri tur — oraliqdan tashqari
        var other = await EmployeeAsync("Boshqa Xodim");
        await EventAsync(other, AttendanceType.In, At(16, 9, 0));
        var otherPending = (await PendingAsync(other)).Single();
        await ProblemAsync(await _admin.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(employee, AttendanceType.Out, At(16, 10, 0), null, Guid.NewGuid(), otherPending.Event.Id), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.OutsideWindow);
        await ProblemAsync(await _admin.PostAsJsonAsync(ApiV2.Routes.AttendanceEvents,
            new CreateManualEventRequest(other, AttendanceType.In, At(16, 10, 0), null, Guid.NewGuid(), otherPending.Event.Id), Api.Json),
            HttpStatusCode.BadRequest, ProblemCodes.OutsideWindow);
        await Ok<EventV2Dto>(await _admin.PostAsJsonAsync(ApiV2.Routes.VoidEvent(otherPending.Event.Id), new VoidEventRequest("xato"), Api.Json));
        await ProblemAsync(await ResolveAsync(otherPending, At(16, 10, 0)), HttpStatusCode.Conflict, ProblemCodes.AlreadyResolved);
        (await EventCountAsync(other, 16)).Should().Be(0);

        // ResolvesEventId'siz qo'lda qo'shish (A11) — oraliq tekshirilmaydi
        await EventAsync(other, AttendanceType.Out, At(16, 23, 0));
    }

    [Fact]
    public async Task Night_shift_window_crosses_midnight_and_schedule_suggestion_comes_from_the_shift()
    {
        // Kunbay: Keldi 22:00 → Ketdi ertasi 06:00 oraliqda (18:00 sig'maydi — taklif yo'q)
        var daily = await EmployeeAsync("Tungi Kunbay");
        await EventAsync(daily, AttendanceType.In, At(16, 22, 0));
        var open = (await PendingAsync(daily)).Single();
        Window(open).Should().Be((At(16, 22, 1), At(17, 14, 0), null));
        await Ok<EventV2Dto>(await ResolveAsync(open, At(17, 6, 0)));
        (await PendingAsync(daily)).Should().BeEmpty();

        // Jadvalli tungi smena 22:00 + 8 soat: chegara H14 (8 + 4 = 12 soat); taklif — smena oxiri / boshi
        var night = await Ok<ScheduleDto>(await _admin.PostAsJsonAsync(ApiV2.Routes.Schedules,
            new SaveScheduleRequest("Tungi 22:00", ScheduleKind.Weekly, "22:00", 8 * 60, 0, [1, 2, 3, 4, 5, 6, 7]), Api.Json));
        var guard = await EmployeeAsync("Tungi Jadvalli", CalcMode.Schedule);
        (await _admin.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(guard), new AssignScheduleRequest(night.Id, new DateOnly(2026, 11, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        await EventAsync(guard, AttendanceType.In, At(14, 21, 55));
        await EventAsync(guard, AttendanceType.Out, At(16, 6, 5)); // yetim — 15.11 Keldi yo'q
        var issues = await PendingAsync(guard);
        issues.Select(Window).Should().Equal(
            (At(14, 21, 56), At(15, 9, 55), At(15, 6, 0)),  // ochiq Keldi: + 12 soat; taklif — 14.11 smenasi oxiri
            (At(15, 18, 5), At(16, 6, 4), At(15, 22, 0)));  // yetim Ketdi: − 12 soat; taklif — 15.11 smenasi boshi
        foreach (var issue in issues)
            await Ok<EventV2Dto>(await ResolveAsync(issue, issue.SuggestedAt!.Value));
        (await PendingAsync(guard)).Should().BeEmpty("taklif bilan qo'shish har doim juftlik — aylanish yo'q");

        // Kunduzgi jadval (namuna: Du–Sh 08:00, 9 soat): taklif smenadan, chegara 13 soat
        var day = (await _admin.GetFromJsonAsync<List<ScheduleDto>>(ApiV2.Routes.Schedules, Api.Json))!.First(s => s.Kind == ScheduleKind.Weekly && s.Start == "08:00");
        var worker = await EmployeeAsync("Kunduzgi Jadvalli", CalcMode.Schedule);
        (await _admin.PutAsJsonAsync(ApiV2.Routes.EmployeeSchedule(worker), new AssignScheduleRequest(day.Id, new DateOnly(2026, 11, 1)), Api.Json))
            .EnsureSuccessStatusCode();
        await EventAsync(worker, AttendanceType.In, At(16, 8, 5));
        await EventAsync(worker, AttendanceType.Out, At(17, 17, 10));
        (await PendingAsync(worker)).Select(Window).Should().Equal(
            (At(16, 8, 6), At(16, 21, 5), At(16, 17, 0)),
            (At(17, 4, 10), At(17, 17, 9), At(17, 8, 0)));
    }

    /// <summary>
    /// Oy boshidagi yarim tundan keyingi yetim Ketdi 01.12 00:30 (+05) — UTC bo'yicha 30.11 19:30 (PostgreSQL shunday qaytaradi): voqea oyi
    /// mahalliy sanadan (dekabr) olinadi; oraliq oldingi oyga o'tadi va noyabrdagi Keldi bilan yopiladi (409 emas).
    /// </summary>
    [Fact]
    public async Task Orphan_out_just_after_month_start_midnight_resolves_with_an_in_from_the_previous_month()
    {
        _server.Clock.Now = new DateTimeOffset(2026, 12, 1, 10, 0, 0, Uz);
        (_admin, _) = await _server.LoginV2Async(_apiKey, "admin", _password);
        var employee = await EmployeeAsync("Tungi Qorovul");
        await EventAsync(employee, AttendanceType.Out, new DateTimeOffset(2026, 12, 1, 0, 30, 0, Uz).ToUniversalTime());

        var orphan = (await PendingAsync(employee)).Single();
        orphan.Kind.Should().Be(PendingKind.OrphanOut);
        Window(orphan).Should().Be((At(30, 8, 30), new DateTimeOffset(2026, 12, 1, 0, 29, 0, Uz), null), "16 soat orqaga — noyabrga o'tadi; 08:00 sig'maydi");
        await Ok<EventV2Dto>(await ResolveAsync(orphan, At(30, 22, 0)));
        (await PendingAsync(employee)).Should().BeEmpty();
    }

    [Fact]
    public async Task Neighbour_within_the_same_minute_leaves_no_window_and_one_minute_window_still_pairs()
    {
        var empty = await EmployeeAsync("Bo'sh Oraliq");
        await EventAsync(empty, AttendanceType.In, At(16, 7, 47, 49));
        await EventAsync(empty, AttendanceType.In, At(16, 7, 47, 59));
        var first = (await PendingAsync(empty)).First();
        Window(first).Should().Be((null, null, null), "07:48 dan oldin keyingi Keldi bor — qo'shib bo'lmaydi, faqat bekor qilish");
        (await ProblemAsync(await ResolveAsync(first, At(16, 7, 48)), HttpStatusCode.BadRequest, ProblemCodes.OutsideWindow))
            .Title.Should().Contain("bekor qiling");

        var single = await EmployeeAsync("Bir Daqiqa");
        await EventAsync(single, AttendanceType.In, At(16, 7, 47, 49));
        await EventAsync(single, AttendanceType.In, At(16, 7, 48, 10));
        var one = (await PendingAsync(single)).First();
        Window(one).Should().Be((At(16, 7, 48), At(16, 7, 48), null));
        await Ok<EventV2Dto>(await ResolveAsync(one, At(16, 7, 48)));
        (await PendingAsync(single)).Should().ContainSingle().Which.Event.OccurredAt.Should().Be(At(16, 7, 48, 10), "faqat keyingi Keldi qoldi");
    }
}
