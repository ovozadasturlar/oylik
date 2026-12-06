using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using Oylik.Contracts;
using Oylik.Data.Sync;

namespace Oylik.Server.Tests;

/// <summary>Taymerli soxta soat: <see cref="Advance"/> muddati kelgan taymerlarni chaqiradi (fon tekshiruvi testlari).</summary>
internal sealed class TimerClock(DateTimeOffset now) : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];

    public DateTimeOffset Now { get; private set; } = now;
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    public int ActiveTimers { get { lock (_timers) return _timers.Count(t => !t.Disposed); } }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(callback, state, Now + dueTime, period);
        lock (_timers)
            _timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        Now += by;
        List<ManualTimer> due;
        lock (_timers)
            due = _timers.Where(t => !t.Disposed && t.Due <= Now).ToList();
        foreach (var t in due)
        {
            t.Due = t.Period > TimeSpan.Zero ? Now + t.Period : DateTimeOffset.MaxValue;
            t.Callback(t.State);
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, DateTimeOffset due, TimeSpan period) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public DateTimeOffset Due { get; set; } = due;
        public TimeSpan Period { get; private set; } = period;
        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Period = period;
            return true;
        }

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// 6.1: lokal — asosiy, global — zaxira (yopishqoq); globalda turganda lokal faqat fonda (30 s); faqat ulanish o'rnatilmasa
/// o'tiladi, o'rtada uzilgan so'rov takrorlanmaydi; server kimligi; LAN qidiruvi. Manzillar — hujjatlar diapazoni / example.
/// </summary>
public sealed class ServerConnectionTests : IAsyncLifetime
{
    private const string Local = "http://192.0.2.19:5000";
    private const string Global = "https://oylik.example.com";

    private readonly TestServer _server = new();
    private readonly TimerClock _clock = new(new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.FromHours(5)));
    private Endpoint _local = null!;
    private Endpoint _global = null!;
    private string _apiKey = null!;
    private Guid _serverId;

    /// <summary>Manzil: so'rovlarni sanaydi; Down — ulanish o'rnatilmaydi; FailRequests — health'dan boshqa so'rovlar xato.</summary>
    private sealed class Endpoint(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public Func<Exception>? Down { get; set; }
        public Func<string, Task>? OnRequest { get; set; }
        public Func<HttpResponseMessage>? FailRequests { get; set; }
        public Func<Exception>? ThrowOnRequests { get; set; }
        public bool HideServerId { get; set; }
        private readonly List<string> _paths = [];
        private readonly SemaphoreSlim _healthsDone = new(0);
        private int _keyed;

        /// <summary>Kelgan so'rovlar yo'li (nusxa; fon probe'lari boshqa oqimda yozadi).</summary>
        public List<string> Paths { get { lock (_paths) return [.. _paths]; } }
        public int KeyedRequests => Volatile.Read(ref _keyed);

        /// <summary>Aniq signal: shu manzilga yana <paramref name="count"/> ta health TUGAGUNCHA (javob yoki xato) kutadi.</summary>
        public async Task WaitHealthsAsync(int count = 1)
        {
            for (var i = 0; i < count; i++)
                (await _healthsDone.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("health kutilgan edi");
        }

        public int Requests => Paths.Count(p => p != Api.Routes.Health);
        public int Healths => Paths.Count(p => p == Api.Routes.Health);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (_paths)
                _paths.Add(path);
            if (request.Headers.Contains(Api.ApiKeyHeader))
                Interlocked.Increment(ref _keyed);
            try
            {
                return await HandleAsync(request, path, ct);
            }
            finally
            {
                if (path == Api.Routes.Health)
                    _healthsDone.Release();
            }
        }

        private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, string path, CancellationToken ct)
        {
            if (OnRequest is { } hook)
                await hook(path);
            if (Down is { } down)
                throw down();
            if (path != Api.Routes.Health)
            {
                if (ThrowOnRequests is { } fail)
                    throw fail();
                if (FailRequests is { } status)
                    return status();
            }
            var response = await base.SendAsync(request, ct);
            if (HideServerId && path == Api.Routes.Health)
            {
                var h = (await response.Content.ReadFromJsonAsync<HealthResponse>(Api.Json, ct))!;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HealthResponse(h.Status, h.ServerTime, h.Version), options: Api.Json) };
            }
            return response;
        }
    }

    private static Exception Refused() => new HttpRequestException(HttpRequestError.ConnectionError, "ulanish rad etildi");

    public async Task InitializeAsync()
    {
        _local = new Endpoint(_server.Server.CreateHandler());
        _global = new Endpoint(_server.Server.CreateHandler());
        var http = _server.CreateClient();
        var res = await http.PostAsJsonAsync(Api.Routes.Installations,
            new RegisterInstallationRequest("Korxona", TestServer.RegistrationKey, Guid.NewGuid()), Api.Json);
        _apiKey = (await res.Content.ReadFromJsonAsync<RegisterInstallationResponse>(Api.Json))!.ApiKey;
        _serverId = (await http.GetFromJsonAsync<HealthResponse>(Api.Routes.Health, Api.Json))!.ServerId!.Value;
    }

    public Task DisposeAsync()
    {
        _server.Dispose();
        return Task.CompletedTask;
    }

    private ServerConnection Connection(string? local = Local, string? global = Global, ServerConnectionOptions? options = null,
        Func<string, HttpMessageHandler?>? extra = null) =>
        new(local, global, _apiKey, _clock,
            url => new HttpClient(extra?.Invoke(url) ?? (url == Local ? _local : _global), disposeHandler: false), options);

    /// <summary>Sinov so'rovi: kalit bilan yetarli v1 yo'l (B4 1b dan beri qurilmalar ro'yxati sessiya talab qiladi).</summary>
    private static async Task<List<EmployeeDto>> Devices(ServerClient c) => [.. await c.GetEmployeesAsync(null)];

    // ---------- Yo'naltirish ----------

    [Fact]
    public async Task Local_is_preferred_and_identity_is_checked_once_per_session()
    {
        using var connection = Connection();
        await connection.RunAsync(Devices);
        await connection.RunAsync(Devices);
        await _global.WaitHealthsAsync(); // parallel global health fonda tugaydi — natija unga bog'liq emas, faqat sanoq

        connection.Route.Should().Be(ServerRoute.Local);
        _local.Paths.Should().Equal(Api.Routes.Health, Api.Routes.Employees, Api.Routes.Employees);
        _global.Paths.Should().Equal([Api.Routes.Health], "faqat birinchi tanlovdagi parallel health");
    }

    [Fact]
    public async Task First_choice_checks_both_addresses_in_parallel_and_waits_max_not_sum()
    {
        // To'siq: har bir health ikkinchisi BOSHLANGUNCHA tugamaydi. Parallel bo'lsa ikkalasi bir zumda o'tadi
        // (kutish = max); ketma-ket bo'lsa lokal globalni hech qachon ko'rmaydi → overlapped=false (30 s — faqat xato holatida).
        var localEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var globalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool localSawGlobal = false, globalSawLocal = false;
        _global.OnRequest = async path =>
        {
            if (path != Api.Routes.Health)
                return;
            globalEntered.TrySetResult();
            globalSawLocal = await Task.WhenAny(localEntered.Task, Task.Delay(TimeSpan.FromSeconds(30))) == localEntered.Task;
        };
        _local.OnRequest = async _ =>
        {
            localEntered.TrySetResult();
            localSawGlobal = await Task.WhenAny(globalEntered.Task, Task.Delay(TimeSpan.FromSeconds(30))) == globalEntered.Task;
        };
        _local.Down = () => ConnectFailure("connect-timeout"); // lokal — ulanish timeout'i (to'siqdan keyin)
        using var connection = Connection();

        await connection.RunAsync(Devices);

        localSawGlobal.Should().BeTrue("lokal health tugamasdan global health boshlandi");
        globalSawLocal.Should().BeTrue("global health tugamasdan lokal health boshlangan edi");
        connection.Route.Should().Be(ServerRoute.Global);
        _global.Paths.Should().Equal([Api.Routes.Health, Api.Routes.Employees], "1 health + 1 so'rov");
        _local.Paths.Should().Equal([Api.Routes.Health], "lokalga 1 health");
    }

    [Fact]
    public async Task Both_dead_at_start_fails_and_the_next_call_chooses_again()
    {
        _local.Down = Refused;
        _global.Down = Refused;
        using var connection = Connection();
        var act = () => connection.RunAsync(Devices);
        await act.Should().ThrowAsync<HttpRequestException>();
        connection.Route.Should().Be(ServerRoute.None);

        _global.Down = null;
        await connection.RunAsync(Devices);
        connection.Route.Should().Be(ServerRoute.Global);
        _local.Requests.Should().Be(0);
    }

    [Fact]
    public async Task Fallback_is_sticky_and_requests_never_try_local_while_on_global()
    {
        _local.Down = Refused;
        Guid? learned = null;
        var routes = new List<ServerRoute>();
        using var connection = Connection(options: new() { OnServerIdLearned = id => { learned = id; return Task.CompletedTask; } });
        connection.RouteChanged += routes.Add;

        await connection.RunAsync(Devices);
        connection.Route.Should().Be(ServerRoute.Global);
        _global.Paths.Should().Equal([Api.Routes.Health, Api.Routes.Employees], "global avval tekshiriladi, so'ng SHU so'rov bir marta");
        learned.Should().Be(_serverId);
        routes.Should().Equal(ServerRoute.Global);

        _local.Down = null; // lokal tirildi — lekin so'rovlar unga urinmaydi (faqat fon tekshiruvi)
        var localBefore = _local.Paths.Count;
        for (var i = 0; i < 5; i++)
            await connection.RunAsync(Devices);
        _local.Paths.Count.Should().Be(localBefore, "globalda turganda har so'rovda lokalga urinish TAQIQ");
        _global.Requests.Should().Be(6);
        connection.Route.Should().Be(ServerRoute.Global);
        connection.HubBaseUrl.Should().Be(Global);
    }

    [Fact]
    public async Task Background_recheck_returns_to_local_only_after_the_interval()
    {
        _local.Down = Refused;
        var routes = new List<ServerRoute>();
        var backToLocal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var connection = Connection();
        connection.RouteChanged += r =>
        {
            lock (routes)
                routes.Add(r);
            if (r == ServerRoute.Local)
                backToLocal.TrySetResult();
        };
        await connection.RunAsync(Devices);
        connection.Preferred.Should().Be(ServerRoute.Global);
        _clock.ActiveTimers.Should().Be(1, "fon tekshiruvi taymeri");

        _local.Down = null;
        var localBefore = _local.Paths.Count;
        _clock.Advance(Api.PrimaryRecheckInterval - TimeSpan.FromSeconds(1));
        _local.Paths.Count.Should().Be(localBefore, "interval o'tmagan");

        _clock.Advance(TimeSpan.FromSeconds(1));
        await backToLocal.Task.WaitAsync(TimeSpan.FromSeconds(30)); // aniq signal: RouteChanged(Local)
        connection.Preferred.Should().Be(ServerRoute.Local);
        _local.Paths.Skip(localBefore).Should().Equal([Api.Routes.Health], "fonda BITTA health");
        routes.Should().Equal(ServerRoute.Global, ServerRoute.Local);
        _clock.ActiveTimers.Should().Be(0, "lokalga qaytildi — taymer to'xtadi");

        await connection.RunAsync(Devices);
        connection.Route.Should().Be(ServerRoute.Local);
        connection.HubBaseUrl.Should().Be(Local);
    }

    [Fact]
    public async Task Background_recheck_keeps_global_while_local_is_still_down()
    {
        _local.Down = Refused;
        using var connection = Connection();
        await connection.RunAsync(Devices);

        await _local.WaitHealthsAsync(); // birinchi tanlovdagi lokal health
        _clock.Advance(Api.PrimaryRecheckInterval);
        await _local.WaitHealthsAsync(); // fon tekshiruvidagi lokal health — muvaffaqiyatsiz, Preferred o'zgarmaydi
        connection.Preferred.Should().Be(ServerRoute.Global);
        await connection.RunAsync(Devices);
        connection.Route.Should().Be(ServerRoute.Global);
    }

    public static TheoryData<string> ConnectFailures => ["refused", "dns", "tls", "connect-timeout"];

    private static Exception ConnectFailure(string kind) => kind switch
    {
        "refused" => Refused(),
        "dns" => new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known."),
        "tls" => new HttpRequestException(HttpRequestError.SecureConnectionError, "SSL"),
        // SocketsHttpHandler.ConnectTimeout (.NET 10 da o'lchangan shakl): TaskCanceled → ichki xatosiz TimeoutException
        _ => new TaskCanceledException("The operation was canceled.",
            new TimeoutException("A connection could not be established within the configured ConnectTimeout.")),
    };

    [Theory]
    [MemberData(nameof(ConnectFailures))]
    public async Task Connection_failures_switch_to_global(string kind)
    {
        _local.Down = () => ConnectFailure(kind);
        using var connection = Connection();
        await connection.RunAsync(Devices);
        connection.Route.Should().Be(ServerRoute.Global);
        ServerConnection.IsConnectFailure(ConnectFailure(kind)).Should().BeTrue();
    }

    public static TheoryData<string> MidRequestFailures => ["dropped", "http-timeout", "server-error"];

    [Theory]
    [MemberData(nameof(MidRequestFailures))]
    public async Task Request_that_reached_the_server_is_not_retried(string kind)
    {
        using var connection = Connection();
        await connection.RunAsync(Devices); // lokal tirik, kimlik tekshirilgan
        var localRequests = _local.Requests;
        switch (kind)
        {
            case "dropped":
                _local.ThrowOnRequests = () => new HttpRequestException("An error occurred while sending the request.",
                    new IOException("forcibly closed"));
                break;
            case "http-timeout": // HttpClient.Timeout (.NET 10 shakli): TimeoutException ichida yana xato bor
                _local.ThrowOnRequests = () => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout",
                    new TimeoutException("The operation was canceled.", new TaskCanceledException()));
                break;
            default:
                _local.FailRequests = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                break;
        }

        var act = () => connection.RunAsync(Devices);
        await act.Should().ThrowAsync<Exception>();

        _local.Requests.Should().Be(localRequests + 1, "takrorlanmaydi");
        _global.Requests.Should().Be(0, "serverga yetib borgan so'rov zaxiraga ham yuborilmaydi");
        connection.Route.Should().Be(ServerRoute.None);
        connection.Preferred.Should().Be(ServerRoute.Local, "keyingi so'rov yo'lni qayta aniqlaydi");
    }

    [Fact]
    public async Task Only_local_address_is_used_alone_and_its_failure_is_reported()
    {
        using var connection = Connection(global: null);
        await connection.RunAsync(Devices);
        connection.Route.Should().Be(ServerRoute.Local);

        _local.Down = Refused;
        var act = () => connection.RunAsync(Devices);
        await act.Should().ThrowAsync<HttpRequestException>();
        connection.Route.Should().Be(ServerRoute.None);
        _global.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_global_address_never_probes_local()
    {
        using var connection = Connection(local: null);
        await connection.RunAsync(Devices);
        connection.Route.Should().Be(ServerRoute.Global);
        _local.Paths.Should().BeEmpty();
        _clock.ActiveTimers.Should().Be(0);
    }

    // ---------- Server kimligi ----------

    [Fact]
    public async Task Fallback_to_a_global_address_of_another_server_is_refused_and_gets_no_key()
    {
        using var other = new TestServer();
        var otherGlobal = new Endpoint(other.Server.CreateHandler());
        _local.Down = Refused;
        using var connection = Connection(options: new() { KnownServerId = _serverId },
            extra: url => url == Global ? otherGlobal : null);

        var act = () => connection.RunAsync(Devices);
        (await act.Should().ThrowAsync<ServerIdentityException>()).Which.Url.Should().Be(Global);
        otherGlobal.Paths.Should().Equal([Api.Routes.Health], "faqat kimlik tekshiruvi");
        otherGlobal.KeyedRequests.Should().Be(0, "o'lik manzilga ApiKey ketmaydi");
        connection.Route.Should().Be(ServerRoute.None);
    }

    [Fact]
    public async Task Local_address_of_another_server_is_dead_and_requests_go_to_the_matching_global()
    {
        using var other = new TestServer();
        var otherLocal = new Endpoint(other.Server.CreateHandler());
        using var connection = Connection(options: new() { KnownServerId = _serverId },
            extra: url => url == Local ? otherLocal : null);

        await connection.RunAsync(Devices);

        connection.Route.Should().Be(ServerRoute.Global);
        otherLocal.KeyedRequests.Should().Be(0);
        otherLocal.Paths.Should().Equal(Api.Routes.Health);
    }

    [Fact]
    public async Task Old_server_without_id_is_accepted_only_while_nothing_is_known()
    {
        _local.HideServerId = true;
        Guid? learned = null;
        using (var fresh = Connection(global: null, options: new() { OnServerIdLearned = id => { learned = id; return Task.CompletedTask; } }))
        {
            await fresh.RunAsync(Devices);
            fresh.Route.Should().Be(ServerRoute.Local);
            learned.Should().BeNull("eski server ID bermaydi");
        }

        var keyed = _local.KeyedRequests;
        using var known = Connection(global: null, options: new() { KnownServerId = _serverId });
        var act = () => known.RunAsync(Devices);
        await act.Should().ThrowAsync<ServerIdentityException>();
        _local.KeyedRequests.Should().Be(keyed, "ID bilinib bo'lgan — ID'siz manzil o'lik");
    }

    [Fact]
    public async Task Server_id_is_learned_once_and_remembered()
    {
        var learned = new List<Guid>();
        using var connection = Connection(options: new() { OnServerIdLearned = id => { learned.Add(id); return Task.CompletedTask; } });
        await connection.RunAsync(Devices);
        await connection.RunAsync(Devices);
        learned.Should().Equal(_serverId);
        connection.KnownServerId.Should().Be(_serverId);
    }

    // ---------- LAN qidiruvi (ulanish ichida) ----------

    private static NetInterface Lan(string ip, bool gateway = true, string name = "Ethernet") =>
        new(name, name, NetworkInterfaceType.Ethernet, true, [IPAddress.Parse(ip)], gateway);

    [Fact]
    public async Task Local_ip_that_stopped_answering_is_rediscovered_by_server_id()
    {
        const string moved = "http://192.168.7.23:5000";
        var probed = new List<string>();
        var discovery = new ServerDiscovery(_clock, () => [Lan("192.168.7.10")], (url, _) =>
        {
            lock (probed)
                probed.Add(url);
            return Task.FromResult<HealthResponse?>(url == moved ? new HealthResponse("ok", _clock.GetUtcNow(), "1", _serverId, 5000) : null);
        });
        string? saved = null;
        var movedEndpoint = new Endpoint(_server.Server.CreateHandler());
        _local.Down = Refused;
        using var connection = Connection(global: null,
            options: new() { KnownServerId = _serverId, Discovery = discovery, OnLocalUrlFound = u => { saved = u; return Task.CompletedTask; } },
            extra: url => url == moved ? movedEndpoint : null);

        await connection.RunAsync(Devices);

        saved.Should().Be(moved);
        connection.LocalUrl.Should().Be(moved);
        connection.Route.Should().Be(ServerRoute.Local);
        movedEndpoint.Requests.Should().Be(1);
        probed.Should().HaveCount(254);
    }

    [Fact]
    public async Task Domain_local_address_is_never_replaced_by_discovery()
    {
        var probes = 0;
        var discovery = new ServerDiscovery(_clock, () => [Lan("192.168.7.10")], (_, _) =>
        {
            Interlocked.Increment(ref probes);
            return Task.FromResult<HealthResponse?>(null);
        });
        using var connection = new ServerConnection("http://server-pc:5000", null, _apiKey, _clock,
            _ => new HttpClient(_local, disposeHandler: false), new() { KnownServerId = _serverId, Discovery = discovery });
        _local.Down = Refused;

        (await connection.TryDiscoverAsync(force: true)).Should().BeFalse();
        probes.Should().Be(0);
        connection.LocalUrl.Should().Be("http://server-pc:5000");
    }

    // ---------- Eski qoidalar ----------

    [Fact]
    public void At_least_one_address_is_required()
    {
        var act = () => new ServerConnection(" ", null, _apiKey);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("http://192.0.2.19:5000", true)]
    [InlineData("192.0.2.19:5000", true)]
    [InlineData("http://127.0.0.1:5000", true)]
    [InlineData("http://[::1]:5000", true)]
    [InlineData("https://192.0.2.19", false)]
    [InlineData("https://oylik.example.com", false)]
    [InlineData("http://oylik.example.com", false)]
    public void Migration_rule_for_old_single_address(string url, bool local) =>
        ServerConnection.IsLocalAddress(url).Should().Be(local);

    [Fact]
    public void Qr_payload_old_phone_reads_server_only()
    {
        // Ikkalasi bo'lsa: Server — global, LocalServer — lokal; eski ilova faqat Server'ni o'qiydi
        var json = System.Text.Json.JsonSerializer.Serialize(new PairingQrPayload(Global, Guid.NewGuid(), "123456", Local), Api.Json);
        json.Should().Contain("\"server\":\"https://oylik.example.com\"").And.Contain("\"localServer\":\"http://192.0.2.19:5000\"");
    }
}

/// <summary>6.1 LAN qidiruvi: ID bo'yicha, cheklovlar, adapter filtri.</summary>
public sealed class ServerDiscoveryTests
{
    private readonly TimerClock _clock = new(new DateTimeOffset(2026, 10, 13, 9, 0, 0, TimeSpan.FromHours(5)));
    private static readonly Guid Id = new("12345678-1234-1234-1234-123456789012");

    private static NetInterface Nic(string ip, bool gateway = true, string name = "Ethernet", bool up = true,
        NetworkInterfaceType type = NetworkInterfaceType.Ethernet) =>
        new(name, name, type, up, [IPAddress.Parse(ip)], gateway);

    private sealed class Probe(Func<string, HealthResponse?> answer)
    {
        public List<string> Urls { get; } = [];

        public Task<HealthResponse?> Run(string url, CancellationToken ct)
        {
            lock (Urls)
                Urls.Add(url);
            return Task.FromResult(answer(url));
        }
    }

    private static HealthResponse Health(Guid? id) => new("ok", DateTimeOffset.UtcNow, "1", id, 5000);

    [Fact]
    public async Task Finds_the_server_with_the_known_id_and_ignores_others()
    {
        var probe = new Probe(url => url switch
        {
            "http://192.168.1.5:5000" => Health(Guid.NewGuid()), // boshqa server
            "http://192.168.1.6:5000" => Health(null),           // eski server (ID'siz)
            "http://192.168.1.77:5000" => Health(Id),
            _ => null,
        });
        var discovery = new ServerDiscovery(_clock, () => [Nic("192.168.1.10")], probe.Run);

        (await discovery.FindAsync(Id, 5000, force: true)).Should().Be("http://192.168.1.77:5000");
        probe.Urls.Should().OnlyContain(u => u.StartsWith("http://192.168.1.") && u.EndsWith(":5000"));
    }

    [Fact]
    public async Task Automatic_search_runs_at_most_once_per_five_minutes_and_force_bypasses()
    {
        var probe = new Probe(_ => null);
        var discovery = new ServerDiscovery(_clock, () => [Nic("10.1.2.3")], probe.Run);

        (await discovery.FindAsync(Id, 5000)).Should().BeNull();
        probe.Urls.Should().HaveCount(254);

        (await discovery.FindAsync(Id, 5000)).Should().BeNull();
        probe.Urls.Should().HaveCount(254, "5 daqiqa o'tmagan — skan yo'q");

        (await discovery.FindAsync(Id, 5000, force: true)).Should().BeNull();
        probe.Urls.Should().HaveCount(508, "Sozlamalardagi [Tekshirish] — cheklovsiz");

        _clock.Advance(Api.DiscoveryMinInterval);
        await discovery.FindAsync(Id, 5000);
        probe.Urls.Should().HaveCount(762);
    }

    [Fact]
    public void Only_private_ipv4_on_physical_adapters_with_a_gateway_are_scanned()
    {
        var subnets = LanAddress.DiscoverySubnets(
        [
            Nic("192.168.1.10"),
            Nic("192.168.1.11"),                                    // o'sha /24 — takror emas
            Nic("172.20.5.9"),
            Nic("10.0.0.4", gateway: false),                        // shlyuzsiz
            Nic("8.8.4.4"),                                         // ommaviy
            Nic("100.101.1.2", name: "Tailscale"),                  // VPN
            Nic("192.168.56.1", name: "VirtualBox Host-Only"),      // virtual
            Nic("172.17.0.1", name: "vEthernet (WSL)"),             // virtual
            Nic("192.168.9.9", up: false),                          // o'chiq
            Nic("127.0.0.1", type: NetworkInterfaceType.Loopback),
        ]);
        subnets.Select(s => s.ToString()).Should().BeEquivalentTo(["192.168.1.0", "172.20.5.0"]);
    }

    [Fact]
    public async Task Nothing_to_scan_means_no_probes()
    {
        var probe = new Probe(_ => Health(Id));
        var discovery = new ServerDiscovery(_clock, () => [Nic("8.8.4.4"), Nic("100.101.1.2", name: "Tailscale")], probe.Run);
        (await discovery.FindAsync(Id, 5000, force: true)).Should().BeNull();
        probe.Urls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(5123, "http://192.0.2.19:5000", 5123)]
    [InlineData(null, "http://192.0.2.19:8099", 8099)]
    [InlineData(null, "http://192.0.2.19", 5000)]
    [InlineData(null, null, 5000)]
    public void Port_comes_from_lan_port_then_local_url_then_5000(int? lanPort, string? local, int expected) =>
        ServerDiscovery.PortFor(lanPort, local).Should().Be(expected);

    [Theory]
    [InlineData("http://192.0.2.19:5000", true)]
    [InlineData("192.0.2.19:5000", true)]
    [InlineData("http://server-pc:5000", false)]
    [InlineData("https://oylik.example.com", false)]
    public void Only_ip_literal_local_addresses_are_replaceable(string url, bool replaceable) =>
        ServerDiscovery.IsReplaceable(url).Should().Be(replaceable);
}
