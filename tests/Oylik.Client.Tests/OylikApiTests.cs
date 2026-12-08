using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Server.Tests;

namespace Oylik.Client.Tests;

/// <summary>
/// B2.0: desktop klienti (<see cref="OylikApi"/>) haqiqiy server bilan (in-process): kirish, xato turlari (409 joriy yozuv bilan,
/// 403, 401 sessiya/parol), sessiya tugashi hodisasi, «server yo'q» va qaytish, protokol, 6.1 zaxira manzil, realtime nudge.
/// </summary>
public sealed class OylikApiTests : IAsyncLifetime
{
    private const string Local = "http://192.0.2.10:5000";
    private const string Global = "https://oylik.example";

    private readonly TestServer _server = new();
    private readonly List<OylikApi> _apis = [];
    private string _apiKey = "";
    private string _password = "";

    public async Task InitializeAsync() => (_, _, _apiKey, _password) = await _server.RegisterV2Async();

    /// <summary>JOIN tanasini ushlab, soxta javob qaytaradi.</summary>
    private sealed class JoinCapture : HttpMessageHandler
    {
        public JoinInstallationRequest? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = System.Text.Json.JsonSerializer.Deserialize<JoinInstallationRequest>(await request.Content!.ReadAsStringAsync(ct), Oylik.Contracts.Api.Json);
            var body = System.Text.Json.JsonSerializer.Serialize(new JoinInstallationResponse(Request!.InstallationId, "kalit", 0), Oylik.Contracts.Api.Json);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")) };
        }
    }

    /// <summary>
    /// 0.3.4 (E1): desktop klienti JOIN so'roviga kompyuter identifikatorini o'zi qo'shadi (server shu kompyuterning eski kalitini
    /// almashtiradi) — desktop'da Windows foydalanuvchisiga bog'langani (perUser).
    /// </summary>
    [Fact]
    public async Task Desktop_join_sends_the_per_user_machine_id()
    {
        const string machine = "0123456789abcdef0123456789abcdef", user = "fedcba9876543210fedcba9876543210";
        using var _ = Oylik.Core.MachineIdentity.Use(perUser => perUser ? user : machine);
        var capture = new JoinCapture();
        await new Oylik.Client.Connection.ServerClient("http://127.0.0.1:5000", null, new HttpClient(capture))
            .JoinAsync(Guid.NewGuid(), "123456", "Sinov-PC");
        capture.Request!.Should().Match<JoinInstallationRequest>(r => r.MachineId == user && r.Kind == ClientKind.Desktop && r.Name == "Sinov-PC");
    }

    /// <summary>
    /// 0.3.4: bitta PC'da (bir MachineGuid, bir xil kompyuter nomi) ikki Windows hisobi — ikki kompyuter: biri ikkinchisining desktop
    /// kalitini bekor qilmaydi (har hisobda o'z server.json/DPAPI); shu hisobdan qayta ulanish — o'zining eski kalitini almashtiradi.
    /// </summary>
    [Fact]
    public async Task Two_windows_accounts_on_one_pc_keep_their_own_desktop_keys()
    {
        const string guid = "0f8fad5b-d9cb-469f-a165-70867728950e";
        var (main, installationId) = await _server.RegisterAsync("Sinov korxona");
        var admin = await _server.AdminAsync(main, installationId);
        async Task<string> JoinAsAsync(string sid)
        {
            var codeRes = await admin.PostAsJsonAsync(Oylik.Contracts.Api.Routes.JoinCodes(installationId), new CreateJoinCodeRequest(ClientKind.Desktop), Oylik.Contracts.Api.Json);
            var code = (await codeRes.Content.ReadFromJsonAsync<JoinCodeResponse>(Oylik.Contracts.Api.Json))!.Code;
            using var _ = Oylik.Core.MachineIdentity.Use(perUser => Oylik.Core.MachineIdentity.FromMachineGuid(guid, perUser ? sid : null));
            return (await new Oylik.Client.Connection.ServerClient("http://localhost", null, _server.CreateClient())
                .JoinAsync(installationId, code, "Kassa-PC")).ApiKey;
        }
        async Task<HttpStatusCode> StatusAsync(string apiKey)
        {
            var http = _server.CreateClient();
            http.DefaultRequestHeaders.Add(Oylik.Contracts.Api.ApiKeyHeader, apiKey);
            return (await http.GetAsync(Oylik.Contracts.Api.Routes.Employees)).StatusCode;
        }

        var first = await JoinAsAsync("S-1-5-21-1004336348-1177238915-682003330-1001");
        var second = await JoinAsAsync("S-1-5-21-1004336348-1177238915-682003330-1002");
        (await StatusAsync(first)).Should().Be(HttpStatusCode.OK, "boshqa Windows hisobi — boshqa kompyuter");
        (await StatusAsync(second)).Should().Be(HttpStatusCode.OK);

        var again = await JoinAsAsync("S-1-5-21-1004336348-1177238915-682003330-1001");
        (await StatusAsync(first)).Should().Be(HttpStatusCode.Unauthorized, "shu hisobdan qayta ulanish — eski kalit almashadi");
        (await StatusAsync(again)).Should().Be(HttpStatusCode.OK);
        (await StatusAsync(second)).Should().Be(HttpStatusCode.OK, "ikkinchi hisob kaliti tegilmaydi");
    }

    public async Task DisposeAsync()
    {
        foreach (var api in _apis)
            await api.DisposeAsync();
        _server.Dispose();
    }

    /// <summary>Faqat global manzil — server; <paramref name="route"/> berilsa, manzil → klient tanlovi (o'lik/soxta).</summary>
    private OylikApi Api(Func<string, HttpClient?>? route = null, string? local = null, string? global = Global, string? device = null)
    {
        var settings = ServerSettings.Create(local, global, _apiKey, Guid.NewGuid(), deviceName: device);
        var api = new OylikApi(settings, _server.Clock, route ?? (_ => _server.CreateClient()),
            _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling); // hub ham in-process (tarmoqqa chiqmaydi)
        _apis.Add(api);
        return api;
    }

    [Fact]
    public async Task Login_then_calls_carry_key_and_session()
    {
        var api = Api();
        (await api.CheckAsync()).Protocol.Should().Be(ApiV2.Protocol);
        api.State.Should().Be(ApiState.Online);

        var session = await api.LoginAsync(" admin ", _password);
        session.User.Role.Should().Be(UserRole.Admin);
        api.Session.Should().Be(session);

        var period = await api.PostAsync<PeriodDto>(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10));
        (await api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ContainSingle(p => p.Id == period.Id);

        await api.LogoutAsync();
        api.Session.Should().BeNull();
        await FluentActions.Awaiting(() => api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods))
            .Should().ThrowAsync<ApiException>().Where(e => e.Status == HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Problem_codes_become_typed_errors_and_conflict_carries_current_row()
    {
        var api = Api();
        await FluentActions.Awaiting(() => api.LoginAsync("admin", "noto'g'ri"))
            .Should().ThrowAsync<InvalidCredentialsException>();
        await api.LoginAsync("admin", _password);

        var user = await api.PostAsync<UserDto>(ApiV2.Routes.Users, new CreateUserRequest("rahbar", "Олим ака", UserRole.Rahbar, "1234-5678"));
        var renamed = await api.PatchAsync<UserDto>(ApiV2.Routes.User(user.Id), new UpdateUserRequest(Name: "Санжар", RowVersion: user.RowVersion));

        var conflict = await FluentActions.Awaiting(() =>
                api.PatchAsync<UserDto>(ApiV2.Routes.User(user.Id), new UpdateUserRequest(Name: "Сардор", RowVersion: user.RowVersion)))
            .Should().ThrowAsync<ConflictException>();
        conflict.Which.CurrentAs<UserDto>()!.Name.Should().Be("Санжар");
        conflict.Which.CurrentAs<UserDto>()!.RowVersion.Should().Be(renamed.RowVersion);

        var rahbar = Api();
        await rahbar.LoginAsync("rahbar", "1234-5678");
        await FluentActions.Awaiting(() => rahbar.PostAsync<PeriodDto>(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10)))
            .Should().ThrowAsync<NoPermissionException>();

        var bad = await FluentActions.Awaiting(() => api.PostAsync<PeriodDto>(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 13)))
            .Should().ThrowAsync<ApiException>();
        bad.Which.Code.Should().Be(ProblemCodes.Validation);
    }

    [Fact]
    public async Task Revoked_session_raises_SessionExpired_once_and_login_restores()
    {
        var api = Api(device: "PC-1");
        await api.LoginAsync("admin", _password);
        var expired = 0;
        api.SessionExpired += () => expired++;

        var other = Api(device: "PC-2");
        await other.LoginAsync("admin", _password);
        var sessions = await other.GetAsync<List<SessionDto>>(ApiV2.Routes.Sessions);
        await other.DeleteAsync(ApiV2.Routes.Session(sessions.Single(s => s.DeviceName == "PC-1").Id));

        await FluentActions.Awaiting(() => api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<SessionExpiredException>();
        expired.Should().Be(1);
        api.Session.Should().BeNull();
        // Parallel/keyingi so'rov (masalan, ekranning fon yuklashi) ham shu turdagi xato — hodisa takrorlanmaydi
        await FluentActions.Awaiting(() => api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<SessionExpiredException>();
        expired.Should().Be(1);

        await api.LoginAsync("admin", _password);
        (await api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().BeEmpty();
    }

    [Fact]
    public async Task Dead_server_is_Unavailable_then_Online_again()
    {
        var online = false;
        var api = Api(_ => online ? _server.CreateClient() : new HttpClient(new DeadHandler()));
        var states = new List<ApiState>();
        api.StateChanged += states.Add;

        await FluentActions.Awaiting(() => api.CheckAsync()).Should().ThrowAsync<ServerUnavailableException>();
        api.State.Should().Be(ApiState.Unavailable);

        online = true;
        await api.CheckAsync();
        api.State.Should().Be(ApiState.Online);
        states.Should().Equal(ApiState.Unavailable, ApiState.Online);
    }

    [Theory]
    [InlineData(null, false)] // eski server (protocol yo'q = 1) — «Server yangilansin»
    [InlineData(3, true)]     // yangi server — «Dastur yangilansin»
    public async Task Protocol_mismatch_is_detected_from_health(int? protocol, bool clientIsOlder)
    {
        var api = Api(_ => new HttpClient(new HealthOnly(protocol)));
        var ex = await FluentActions.Awaiting(() => api.CheckAsync()).Should().ThrowAsync<ProtocolMismatchException>();
        ex.Which.ClientIsOlder.Should().Be(clientIsOlder);
        api.State.Should().Be(ApiState.ProtocolMismatch);
        await FluentActions.Awaiting(() => api.LoginAsync("admin", _password)).Should().ThrowAsync<ProtocolMismatchException>();
    }

    [Fact]
    public async Task Dead_local_address_falls_back_to_global()
    {
        var api = Api(url => url.StartsWith(Local, StringComparison.Ordinal) ? new HttpClient(new DeadHandler()) : _server.CreateClient(),
            local: Local, global: Global);
        await api.LoginAsync("admin", _password);
        (await api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().BeEmpty();
        api.State.Should().Be(ApiState.Online);
    }

    [Fact]
    public async Task Writes_arrive_as_nudges_over_realtime()
    {
        var api = Api();
        var nudges = new List<SyncNudge>();
        var got = new TaskCompletionSource();
        api.Nudged += n =>
        {
            lock (nudges)
                nudges.Add(n);
            if (n.Topic == SyncTopic.Payroll)
                got.TrySetResult();
        };
        var connected = new TaskCompletionSource();
        api.RealtimeChanged += s =>
        {
            if (s == Oylik.Client.Connection.RealtimeState.Connected)
                connected.TrySetResult();
        };
        await api.LoginAsync("admin", _password);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10)); // kirish hub'ni kutmaydi — fonda ulanadi

        var period = await api.PostAsync<PeriodDto>(ApiV2.Routes.Periods, new CreatePeriodRequest(2026, 10));
        await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lock (nudges)
            nudges.Should().Contain(n => n.Topic == SyncTopic.Payroll && n.Id == period.Id);

        await api.LogoutAsync();
        api.RealtimeState.Should().Be(Oylik.Client.Connection.RealtimeState.Off);
    }

    private sealed class DeadHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "unreachable");
    }

    private sealed class HealthOnly(int? protocol) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new HealthResponse("ok", DateTimeOffset.UnixEpoch, "1.0", Guid.NewGuid(), null, protocol), Contracts.Api.Json);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
