using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Data;
using Oylik.Data.Sync;
using Domain = Oylik.Core.Domain;
using Oylik.Legacy;
using Oylik.Legacy.Sync;

namespace Oylik.Server.Tests;

/// <summary>
/// TZ 6.2 «Server bazasi yo'qolgan»: desktop boshqa (yangi, bo'sh) serverga o'tganda BARCHA xodimlar va BARCHA voqealar
/// (telefondan tortilganlari va bekor qilinganlari ham) qayta yuboriladi — 500 talik bo'laklarda, Id o'zgarmaydi.
/// O'sha serverga qayta kalit — faqat pull.
/// </summary>
public sealed class NewServerRepushTests : IAsyncLifetime
{
    private static readonly TimeSpan Uz = TimeSpan.FromHours(5);
    private const int PhoneEvents = 1190;

    private readonly TestServer _old = new();
    private readonly TestServer _new = new();
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-repush-tests-" + Guid.NewGuid().ToString("N"));
    private PayrollService _desktop = null!;
    private ServerSync _sync = null!;
    private Counting _oldHttp = null!;
    private Counting _newHttp = null!;
    private HttpClient _oldClient = null!;
    private HttpClient _newClient = null!;

    /// <summary>Server so'rovlarini sanaydi: "METHOD /path".</summary>
    private sealed class Counting(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<string> Requests { get; } = [];

        public int Count(HttpMethod method, string path) => Requests.Count(r => r == $"{method} {path}");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return base.SendAsync(request, ct);
        }
    }

    public async Task InitializeAsync()
    {
        var paths = new AppPaths(_home);
        paths.EnsureCreated();
        _desktop = new PayrollService(paths, _old.Clock);
        await _desktop.InitializeAsync(dailyBackup: false);
        _sync = new ServerSync(_desktop);
        _oldHttp = new Counting(_old.Server.CreateHandler());
        _newHttp = new Counting(_new.Server.CreateHandler());
        _oldClient = new HttpClient(_oldHttp, disposeHandler: false) { BaseAddress = _old.Server.BaseAddress };
        _newClient = new HttpClient(_newHttp, disposeHandler: false) { BaseAddress = _new.Server.BaseAddress };
    }

    public Task DisposeAsync()
    {
        _desktop.Dispose();
        _old.Dispose();
        _new.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private static async Task<Guid> ServerIdOf(HttpClient http) =>
        (await http.GetFromJsonAsync<HealthResponse>(Api.Routes.Health, Api.Json))!.ServerId!.Value;

    private async Task<string> RegisterAsync(HttpClient http)
    {
        var res = await new ServerClient(http.BaseAddress!.ToString(), null, http)
            .RegisterAsync("Korxona", TestServer.RegistrationKey, _desktop.Settings.InstallationId);
        var server = http == _oldClient ? _old : _new;
        server.Remember(res);
        // B4 (1b): eski desktop sinxroni qurilmalar ro'yxatini ham oladi — sinovda admin sessiyasi bilan
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await server.AdminTokenAsync(res.ApiKey));
        return res.ApiKey;
    }

    /// <summary>
    /// B4 (1g): o'sha serverda tiklash — qayta ro'yxat 409, yangi kalit faqat operator kodi bilan
    /// (<c>admin join-code --kind desktop</c> → JOIN).
    /// </summary>
    private async Task<string> RekeyByOperatorAsync(HttpClient http)
    {
        var id = _desktop.Settings.InstallationId;
        string output;
        using (var scope = _old.Services.CreateScope())
        {
            var writer = new StringWriter();
            (await AdminCli.RunAsync(["admin", "join-code", "--installation", id.ToString(), "--kind", "desktop"],
                scope.ServiceProvider.GetRequiredService<ServerDb>(), _old.Clock, writer)).Should().Be(AdminCli.Ok);
            output = writer.ToString();
        }
        var code = System.Text.RegularExpressions.Regex.Match(output, @"uchun\): ([0-9]{6})").Groups[1].Value;
        var join = await _old.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(id, code, "Korxona"), Api.Json);
        join.EnsureSuccessStatusCode();
        var apiKey = (await join.Content.ReadFromJsonAsync<JoinInstallationResponse>(Api.Json))!.ApiKey;
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await _old.AdminTokenAsync(apiKey, id));
        return apiKey;
    }

    private ServerClient Client(HttpClient http) => new(http.BaseAddress!.ToString(), _desktop.Settings.ApiKey, http);

    /// <summary>
    /// Eski serverda to'liq sinxronlangan desktop: 2 xodim, telefondan 1190 voqea (tortilgan: PendingPush=false, ServerSeq bor),
    /// 10 qo'lda voqea (2 tasi bekor qilingan) — jami 1200.
    /// </summary>
    private async Task<(Domain.Employee Olim, Domain.Employee Sardor, Guid[] Voided)> SyncedOnOldServerAsync()
    {
        var olim = await _desktop.CreateEmployeeAsync("Олим ака", 6_000_000, null, null);
        var sardor = await _desktop.CreateEmployeeAsync("Сардор", 7_000_000, null, null);
        await _desktop.SaveServerConnectionAsync(null, _oldClient.BaseAddress!.ToString(), await RegisterAsync(_oldClient), await ServerIdOf(_oldClient));
        await _sync.RunAsync(Client(_oldClient));

        var code = await new ServerClient(_oldClient.BaseAddress!.ToString(), _desktop.Settings.ApiKey,
            await _old.AdminHttpAsync(_desktop.Settings.ApiKey!, _desktop.Settings.InstallationId)).CreatePairingCodeAsync(_desktop.Settings.InstallationId);
        var pair = await _oldClient.PostAsJsonAsync(Api.Routes.PairDevice,
            new PairDeviceRequest(_desktop.Settings.InstallationId, code.Code, "Qorovul-1"), Api.Json);
        var phone = _old.Bearer((await pair.Content.ReadFromJsonAsync<PairDeviceResponse>(Api.Json))!.DeviceToken);
        var start = new DateTimeOffset(2026, 9, 1, 8, 0, 0, Uz);
        var taps = Enumerable.Range(0, PhoneEvents).Select(i => new AttendanceEventDto(Guid.NewGuid(), i % 4 < 2 ? olim.Id : sardor.Id,
            i % 2 == 0 ? AttendanceType.In : AttendanceType.Out, start.AddMinutes(i * 37), null)).ToList();
        foreach (var chunk in taps.Chunk(Api.MaxEventsPageSize))
            (await phone.PostAsJsonAsync(Api.Routes.Events, chunk, Api.Json)).EnsureSuccessStatusCode();

        var voided = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            var e = await _desktop.AddManualEventAsync(olim, i % 2 == 0 ? Domain.AttendanceEventType.In : Domain.AttendanceEventType.Out,
                new DateTimeOffset(2026, 11, 2 + i / 2, i % 2 == 0 ? 9 : 18, 0, 0, Uz), null);
            if (i >= 8)
            {
                await _desktop.VoidEventAsync(e, "Xato");
                voided.Add(e.Id);
            }
        }
        await _sync.RunAsync(Client(_oldClient));

        _desktop.PendingPushEvents.Should().BeEmpty();
        _desktop.EmployeesPendingPush().Should().BeEmpty();
        return (olim, sardor, [.. voided]);
    }

    private async Task<List<ServerEventDto>> AllEventsOn(HttpClient http)
    {
        var all = new List<ServerEventDto>();
        long since = 0;
        while (true)
        {
            var page = await Client(http).GetEventsAsync(since);
            if (page.Events.Count == 0)
                return all;
            all.AddRange(page.Events);
            since = page.LastSeq;
        }
    }

    [Fact]
    public async Task Registering_on_another_server_pushes_every_employee_and_event_in_chunks()
    {
        var (olim, sardor, voided) = await SyncedOnOldServerAsync();
        var localIds = _desktop.AttendanceEvents.Select(e => e.Id).ToHashSet();
        localIds.Should().HaveCount(PhoneEvents + 10);

        // Yangi (bo'sh) server: ro'yxatdan o'tish — eslab qolingandan boshqa ServerId
        await _desktop.SaveServerConnectionAsync(null, _newClient.BaseAddress!.ToString(), await RegisterAsync(_newClient), await ServerIdOf(_newClient));
        _desktop.EmployeesPendingPush().Should().HaveCount(2);
        _desktop.PendingPushEvents.Should().HaveCount(PhoneEvents + 10).And.OnlyContain(e => e.ServerSeq == null);

        await _sync.RunAsync(Client(_newClient));

        _newHttp.Count(HttpMethod.Put, Api.Routes.Employees).Should().Be(1);
        _newHttp.Count(HttpMethod.Post, Api.Routes.Events).Should().Be(3, "1200 voqea — 500 + 500 + 200");
        var onServer = await AllEventsOn(_newClient);
        onServer.Select(e => e.Id).Should().BeEquivalentTo(localIds, "Id o'zgarmaydi");
        onServer.Where(e => e.IsVoided).Select(e => e.Id).Should().BeEquivalentTo(voided, "bekor qilish holati bilan");
        onServer.Should().OnlyContain(e => e.DeviceId == null, "desktop yuborgani — qurilma belgisi yangi serverda yo'q");
        (await Client(_newClient).GetEmployeesAsync(null)).Select(e => e.Id).Should().BeEquivalentTo([olim.Id, sardor.Id]);

        _desktop.PendingPushEvents.Should().BeEmpty();
        _desktop.EmployeesPendingPush().Should().BeEmpty();
        _desktop.AttendanceEvents.Should().OnlyContain(e => e.ServerSeq != null, "yangi serverdan qayta tortildi");

        // Keyingi sinxron — qayta yuborish yo'q
        var posts = _newHttp.Count(HttpMethod.Post, Api.Routes.Events);
        await _sync.RunAsync(Client(_newClient));
        _newHttp.Count(HttpMethod.Post, Api.Routes.Events).Should().Be(posts);
        _newHttp.Count(HttpMethod.Put, Api.Routes.Employees).Should().Be(1);
    }

    [Fact]
    public async Task Switch_server_marks_everything_for_push_and_registration_then_sends_it()
    {
        await SyncedOnOldServerAsync();
        var newId = await ServerIdOf(_newClient);

        await _desktop.SwitchServerAsync(null, _newClient.BaseAddress!.ToString(), newId);
        _desktop.Settings.ApiKey.Should().BeNull();
        _desktop.Settings.ServerId.Should().Be(newId);
        _desktop.PendingPushEvents.Should().HaveCount(PhoneEvents + 10);

        await _desktop.SaveServerConnectionAsync(null, _newClient.BaseAddress!.ToString(), await RegisterAsync(_newClient), newId);
        await _sync.RunAsync(Client(_newClient));

        (await AllEventsOn(_newClient)).Should().HaveCount(PhoneEvents + 10);
        _newHttp.Count(HttpMethod.Post, Api.Routes.Events).Should().Be(3);
    }

    [Fact]
    public async Task Rekey_on_the_same_server_only_pulls()
    {
        await SyncedOnOldServerAsync();
        var posts = _oldHttp.Count(HttpMethod.Post, Api.Routes.Events);
        var puts = _oldHttp.Count(HttpMethod.Put, Api.Routes.Employees);

        // Tiklash: o'sha server (ServerId o'sha) — yangi kalit (operator kodi bilan)
        await _desktop.SaveServerConnectionAsync(null, _oldClient.BaseAddress!.ToString(), await RekeyByOperatorAsync(_oldClient), await ServerIdOf(_oldClient));
        _desktop.PendingPushEvents.Should().BeEmpty();
        _desktop.EmployeesPendingPush().Should().BeEmpty();
        await _sync.RunAsync(Client(_oldClient));

        _oldHttp.Count(HttpMethod.Post, Api.Routes.Events).Should().Be(posts, "qayta yuborish yo'q");
        _oldHttp.Count(HttpMethod.Put, Api.Routes.Employees).Should().Be(puts);
        _desktop.Settings.LastEventSeq.Should().BeGreaterThan(0, "to'liq pull");
    }

    [Fact]
    public async Task Server_id_not_yet_known_is_treated_as_the_same_server()
    {
        await SyncedOnOldServerAsync();
        await _desktop.SaveServerConnectionAsync(null, null, null); // uzish — kimlik saqlanadi
        _desktop.Settings.ServerId.Should().NotBeNull();
        _desktop.PendingPushEvents.Should().BeEmpty();
    }
}
