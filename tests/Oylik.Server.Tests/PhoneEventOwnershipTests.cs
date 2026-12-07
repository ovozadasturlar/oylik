using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;

namespace Oylik.Server.Tests;

/// <summary>
/// B4 (1j): telefon (v1) faqat O'ZI yozgan voqeani bekor qiladi — boshqa telefon, terminal (agent) va qo'lda yozilgan voqea 403
/// (APK: 4xx — doimiy, VoidPending tashlanadi). Telefon yozuvlari (voqea, bekor qilish) auditga — Machine = telefon nomi.
/// </summary>
public sealed class PhoneEventOwnershipTests : IAsyncLifetime
{
    private readonly TestServer _server = new();
    private HttpClient _desktop = null!, _bux = null!, _phone1 = null!, _phone2 = null!, _agent = null!;
    private Guid _installation;
    private readonly EmployeeDto _olim = TestServer.Employee("Олим ака") with { TabelNo = "1" };
    private readonly Guid _terminal = Guid.NewGuid();

    private static DateTimeOffset At(int hour, int minute = 0) => new(2026, 10, 12, hour, minute, 0, TimeSpan.FromHours(5));

    public async Task InitializeAsync()
    {
        string apiKey, password;
        (_desktop, _installation, apiKey, password) = await _server.RegisterV2Async();
        (_bux, _) = await _server.LoginV2Async(apiKey, "admin", password);
        await TestServer.PutEmployeesAsync(_desktop, _olim);
        (_phone1, _) = await _server.PairAsync(_desktop, _installation, "Qorovul-1");
        (_phone2, _) = await _server.PairAsync(_desktop, _installation, "Qorovul-2");

        var admin = await _server.AdminAsync(_desktop, _installation);
        var code = (await (await admin.PostAsJsonAsync(Api.Routes.JoinCodes(_installation), new CreateJoinCodeRequest(ClientKind.Agent), Api.Json))
            .Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        var join = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(_installation, code, "Agent", ClientKind.Agent), Api.Json);
        join.EnsureSuccessStatusCode();
        _agent = _server.CreateClient();
        _agent.DefaultRequestHeaders.Add(Api.ApiKeyHeader, (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey);
    }

    public Task DisposeAsync()
    {
        _server.Dispose();
        return Task.CompletedTask;
    }

    private AttendanceEventDto Event(AttendanceType type, int hour, int minute = 0, Guid? device = null) =>
        new(Guid.NewGuid(), _olim.Id, type, At(hour, minute), device);

    private static async Task<PostEventsResponse> PostAsync(HttpClient client, params AttendanceEventDto[] events)
    {
        var res = await client.PostAsJsonAsync(Api.Routes.Events, events, Api.Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<PostEventsResponse>(Api.Json))!;
    }

    private static Task<HttpResponseMessage> VoidAsync(HttpClient client, Guid id, string reason = "Xato bosildi") =>
        client.PostAsJsonAsync(Api.Routes.VoidEvent(id), new VoidEventRequest(reason), Api.Json);

    private async Task<List<ServerEventDto>> EventsAsync() =>
        (await _desktop.GetFromJsonAsync<EventsPageResponse>(Api.Routes.Events + "?sinceSeq=0", Api.Json))!.Events.ToList();

    private async Task<List<AuditEntryDto>> AuditAsync() =>
        (await _bux.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?employeeId={_olim.Id}", Api.Json))!.Items
        .Where(a => a.Action.StartsWith("AttendanceEvent.", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task Phone_voids_only_events_it_wrote_itself()
    {
        var own = Event(AttendanceType.In, 8);
        var otherPhone = Event(AttendanceType.In, 8, 5);
        var manual = Event(AttendanceType.In, 8, 10);
        var terminal = Event(AttendanceType.In, 8, 15, _terminal);
        await PostAsync(_phone1, own);
        await PostAsync(_phone2, otherPhone);
        await PostAsync(_desktop, manual);
        (await PostAsync(_agent, terminal)).Accepted.Should().Equal(terminal.Id);

        foreach (var foreign in new[] { otherPhone, manual, terminal })
        {
            var res = await VoidAsync(_phone1, foreign.Id);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, "telefon boshqa manba voqeasini bekor qilmaydi");
            (await res.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Title.Should().Contain("o'zi yozgan");
        }
        (await EventsAsync()).Where(e => e.IsVoided).Should().BeEmpty("rad etilgan bekor qilish hech narsani o'zgartirmaydi");

        (await VoidAsync(_phone1, own.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await VoidAsync(_phone1, own.Id)).StatusCode.Should().Be(HttpStatusCode.OK, "takror — zararsiz");
        (await VoidAsync(_phone2, own.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "bekor qilingan bo'lsa ham — boshqa telefonniki");
        (await VoidAsync(_phone1, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Desktop (v1 kalit) — avvalgidek har qanday voqeani bekor qiladi
        (await VoidAsync(_desktop, otherPhone.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EventsAsync()).Where(e => e.IsVoided).Select(e => e.Id).Should().BeEquivalentTo([own.Id, otherPhone.Id]);
    }

    [Fact]
    public async Task Phone_writes_and_voids_are_audited_with_the_phone_name()
    {
        var inn = Event(AttendanceType.In, 8);
        var outt = Event(AttendanceType.Out, 18, 30);
        await PostAsync(_phone1, inn, outt);
        (await PostAsync(_phone1, inn)).Duplicate.Should().Equal(inn.Id);
        await PostAsync(_desktop, Event(AttendanceType.In, 9));
        await PostAsync(_agent, Event(AttendanceType.In, 9, 5, _terminal));
        (await VoidAsync(_phone2, inn.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var audit = await AuditAsync();
        audit.Should().HaveCount(2, "faqat telefonning yangi voqealari; takror, desktop, agent va rad etilgan bekor qilish yozilmaydi");
        audit.Should().AllSatisfy(a =>
        {
            a.Machine.Should().Be("Qorovul-1");
            a.UserLogin.Should().Be(Endpoints.PhoneAuditLogin);
            a.Action.Should().Be("AttendanceEvent.Added");
            a.EmployeeId.Should().Be(_olim.Id);
        });
        audit.Select(a => a.NewValue).Should().BeEquivalentTo(["Олим ака — Keldi 12.10.2026 08:00", "Олим ака — Ketdi 12.10.2026 18:30"]);

        (await VoidAsync(_phone1, inn.Id, "  Boshqa xodim bosildi ")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await VoidAsync(_phone1, inn.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        var voided = (await AuditAsync()).Where(a => a.Action == "AttendanceEvent.Voided").ToList();
        voided.Should().ContainSingle("takror bekor qilish auditga qayta tushmaydi");
        voided[0].Should().Match<AuditEntryDto>(a => a.Machine == "Qorovul-1" && a.Target == "Boshqa xodim bosildi"
            && a.OldValue == "Олим ака — Keldi 12.10.2026 08:00" && a.NewValue == null);

        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
        (await db.AuditLog.Where(a => a.Field == "Added" || a.Field == "Voided").Select(a => a.EntityId).ToListAsync())
            .Should().BeEquivalentTo([inn.Id, outt.Id, inn.Id]);
    }
}
