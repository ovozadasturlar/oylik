using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using Avalonia.Headless.XUnit;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;

namespace Oylik.Desktop.Tests;

/// <summary>
/// B4 (3d, 1/4 #4): server IP'si o'zgarsa desktop «Server yo'q»da qolib ketmaydi — LAN'dan server ID bo'yicha topadi va server.json
/// ga yozadi; «Mahalliy tarmoqdan qidirish» va «Manzilni o'zgartirish» (faqat SHU serverga, tekshiruvdan keyin; boshqa server —
/// rad, fayl o'zgarmaydi); real-time hub yangi manzilga o'tadi.
/// </summary>
public sealed class V2ServerAddressTests : IAsyncLifetime
{
    // Qidiruv faqat xususiy tarmoqlarni ko'radi (RFC 1918) — shuning uchun qidiruv testlarida 192.168.7.x
    private const string Old = "http://192.168.7.10:5000";
    private const string Moved = "http://192.168.7.23:5000";
    private const string Typed = "http://192.0.2.23:5000";
    private const string Foreign = "http://192.0.2.99:5000";
    private const string OldVersion = "http://192.0.2.50:5000";
    private const string Global = "https://oylik.example";
    private readonly TestServer _server = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-v2address-" + Guid.NewGuid().ToString("N"));
    private readonly List<OylikApi> _apis = [];
    private readonly List<ShellViewModel> _shells = [];
    private readonly HashSet<string> _alive = new(StringComparer.OrdinalIgnoreCase) { Moved, Typed, Global };
    private readonly List<string> _hubUrls = [];
    private ClientHome _home = null!;
    private string _apiKey = "";
    private string _password = "";
    private Guid _serverId;

    public async Task InitializeAsync()
    {
        (_, _, _apiKey, _password) = await _server.RegisterV2Async();
        _serverId = (await _server.CreateClient().GetFromJsonAsync<HealthResponse>(Api.Routes.Health, Api.Json))!.ServerId!.Value;
        _home = new ClientHome(_root);
        _home.EnsureCreated();
    }

    public async Task DisposeAsync()
    {
        foreach (var shell in _shells)
            shell.Dispose();
        foreach (var a in _apis)
            await a.DisposeAsync();
        _server.Dispose();
        Strings.SetLanguage(UiLanguage.UzLatn);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private HttpClient Http(string url) =>
        url.Equals(Foreign, StringComparison.OrdinalIgnoreCase) ? new HttpClient(new OtherServer())
        : url.Equals(OldVersion, StringComparison.OrdinalIgnoreCase) ? new HttpClient(new WithoutProtocol())
        : _alive.Contains(url) ? _server.CreateClient()
        : new HttpClient(new Dead());

    private ServerSettings Saved(string? local = Old, string? global = null)
    {
        var settings = ServerSettings.Create(local, global, _apiKey, Guid.NewGuid(), _serverId, "Sinov kompyuter");
        settings.Write(_home);
        return settings;
    }

    private OylikApi Connect(ServerSettings settings, ServerDiscovery? discovery = null)
    {
        var api = new OylikApi(settings, _server.Clock, Http, url =>
        {
            lock (_hubUrls)
                _hubUrls.Add(url);
            return _server.Server.CreateHandler();
        }, HttpTransportType.LongPolling, discovery: discovery, saveSettings: s => s.Write(_home));
        _apis.Add(api);
        return api;
    }

    private ServerDiscovery Discovery(Func<string, bool> answers) =>
        new(_server.Clock, () => [new NetInterface("Ethernet", "Ethernet", NetworkInterfaceType.Ethernet, true, [IPAddress.Parse("192.168.7.5")], true)],
            (url, _) => Task.FromResult(answers(url)
                ? new HealthResponse("ok", _server.Clock.GetUtcNow(), "1", _serverId, 5000, ApiV2.Protocol)
                : null));

    private ServerSettings File => ServerSettings.Read(_home)!;

    [Fact]
    public async Task Server_that_moved_on_the_lan_is_found_by_id_and_saved()
    {
        var changes = new List<ServerSettings>();
        var api = Connect(Saved(), Discovery(url => url == Moved));
        api.SettingsChanged += changes.Add;

        await api.CheckAsync(); // eski IP javob bermaydi → qidiruv → topilgan manzil bilan bir marta

        api.State.Should().Be(ApiState.Online);
        api.Settings.LocalUrl.Should().Be(Moved);
        File.LocalUrl.Should().Be(Moved, "keyingi ishga tushishda ham yangi manzil");
        File.ApiKey.Should().Be(_apiKey);
        File.ServerId.Should().Be(_serverId);
        changes.Should().ContainSingle().Which.LocalUrl.Should().Be(Moved);
        (await api.LoginAsync("admin", _password)).User.Login.Should().Be("admin");
    }

    [Fact]
    public async Task Address_is_changed_by_hand_only_to_the_same_server()
    {
        var api = Connect(Saved());
        var editor = new ServerAddressEditor(api);
        var changed = 0;
        editor.Changed += () => changed++;
        await FluentActions.Awaiting(() => api.CheckAsync()).Should().ThrowAsync<ServerUnavailableException>();

        editor.EditCommand.Execute(null);
        editor.IsEditing.Should().BeTrue();
        editor.LocalUrl.Should().Be(Old, "joriy manzil oldindan to'ldiriladi");

        async Task<string?> SaveAsync(string local, string global = "")
        {
            (editor.LocalUrl, editor.GlobalUrl) = (local, global);
            await editor.SaveCommand.ExecuteAsync(null);
            return editor.Message;
        }
        (await SaveAsync("", " ")).Should().Be(Strings.ServerUrlRequired);
        (await SaveAsync("ftp://192.0.2.23")).Should().Be(Strings.ServerUrlInvalid);
        (await SaveAsync("http://192.0.2.77:5000")).Should().StartWith(Strings.ServerUnreachable("").TrimEnd());
        (await SaveAsync(Foreign)).Should().Be(Strings.ServerAddressOtherServer(Foreign), "kalit boshqa serverniki emas");
        (await SaveAsync(Typed, Foreign)).Should().Be(Strings.ServerAddressOtherServer(Foreign), "global ham shu server bo'lsin");
        changed.Should().Be(0);
        editor.IsEditing.Should().BeTrue();
        File.LocalUrl.Should().Be(Old, "rad etilgan manzil saqlanmaydi");
        api.Settings.LocalUrl.Should().Be(Old);

        (await SaveAsync(Typed + "/", " " + Global)).Should().BeNull();
        editor.Result.Should().Be(Strings.ServerAddressSaved);
        editor.IsEditing.Should().BeFalse();
        changed.Should().Be(1);
        (File.LocalUrl, File.GlobalUrl, File.ApiKey, File.ServerId).Should().Be((Typed, Global, _apiKey, _serverId));
        await api.CheckAsync();
        api.State.Should().Be(ApiState.Online);
        (await api.LoginAsync("admin", _password)).User.Login.Should().Be("admin");

        editor.EditCommand.Execute(null);
        editor.CancelCommand.Execute(null);
        editor.IsEditing.Should().BeFalse();
        File.LocalUrl.Should().Be(Typed);
    }

    [Fact]
    public async Task Find_button_searches_the_lan_even_right_after_an_automatic_search()
    {
        var found = false;
        var api = Connect(Saved(), Discovery(url => found && url == Moved));
        var editor = new ServerAddressEditor(api);
        var changed = 0;
        editor.Changed += () => changed++;
        await FluentActions.Awaiting(() => api.CheckAsync()).Should().ThrowAsync<ServerUnavailableException>(); // avtomatik qidiruv — topmadi

        await editor.FindCommand.ExecuteAsync(null);
        editor.Message.Should().Be(Strings.ServerNotFoundOnLan);
        editor.Result.Should().BeNull();
        changed.Should().Be(0);

        found = true; // server kompyuteri yoqildi; 5 daqiqalik chegara tugmaga tegishli emas
        await editor.FindCommand.ExecuteAsync(null);
        editor.Message.Should().BeNull();
        editor.Result.Should().Be(Strings.ServerFoundOnLan(Moved));
        changed.Should().Be(1);
        File.LocalUrl.Should().Be(Moved);
        await api.CheckAsync();
        api.State.Should().Be(ApiState.Online);
    }

    [Fact]
    public async Task Realtime_hub_follows_the_new_address()
    {
        _alive.Add(Old);
        var api = Connect(Saved());
        await api.LoginAsync("admin", _password);
        await WaitAsync(() => api.RealtimeState == RealtimeState.Connected);
        HubUrls().Should().OnlyContain(u => u == Old);

        (await api.ChangeAddressesAsync(Typed, null)).Ok.Should().BeTrue();

        await WaitAsync(() => HubUrls().Contains(Typed) && api.RealtimeState == RealtimeState.Connected);
        HubUrls().Last().Should().Be(Typed, "hub qayta ulanish uchun eski manzilni kutmaydi");
    }

    [Fact]
    public async Task Snapshot_or_test_api_without_a_save_callback_keeps_the_file()
    {
        var settings = Saved();
        var api = new OylikApi(settings, _server.Clock, Http, discovery: Discovery(url => url == Moved));
        _apis.Add(api);
        await api.CheckAsync();
        api.Settings.LocalUrl.Should().Be(Moved);
        File.LocalUrl.Should().Be(Old, "--snapshot / --server — server.json yozilmaydi");
    }

    private ShellViewModel Shell(OylikApi api, ServerSettings settings)
    {
        // Fon qayta urinishi o'zi ishlamaydi — qatlamdan chiqish faqat manzil o'zgargandagi darhol urinishdan
        var shell = new ShellViewModel(api, settings, _home, new TimersNeverFire(), ui: a => a());
        _shells.Add(shell);
        return shell;
    }

    private async Task SignInAsync(ShellViewModel shell)
    {
        shell.Login = "admin";
        shell.Password = _password;
        await shell.SignInAsync();
        shell.Overlay.Should().Be(ShellOverlay.None);
    }

    [AvaloniaFact]
    public async Task Server_missing_screen_takes_a_new_address_and_keeps_the_session()
    {
        _alive.Add(Old);
        var settings = Saved();
        var shell = Shell(Connect(settings), settings);
        await shell.StartAsync();
        await SignInAsync(shell);
        shell.Navigate(V2Page.Settings);
        var settingsPage = (SettingsPageViewModel)shell.CurrentPage!;
        shell.Navigate(V2Page.Employees);
        var page = shell.CurrentPage;

        _alive.Remove(Old); // DHCP server IP'sini almashtirdi
        await FluentActions.Awaiting(() => shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().ThrowAsync<ServerUnavailableException>();
        shell.Overlay.Should().Be(ShellOverlay.ServerMissing);
        shell.AddressText.Should().Contain(Old);

        shell.AddressEditor.EditCommand.Execute(null);
        shell.AddressEditor.LocalUrl = Foreign;
        await shell.AddressEditor.SaveCommand.ExecuteAsync(null);
        shell.AddressEditor.Message.Should().Be(Strings.ServerAddressOtherServer(Foreign));
        shell.Overlay.Should().Be(ShellOverlay.ServerMissing, "boshqa server — saqlanmaydi, ulanmaydi");

        shell.AddressEditor.LocalUrl = Typed;
        await shell.AddressEditor.SaveCommand.ExecuteAsync(null);
        await WaitAsync(() => shell.Overlay != ShellOverlay.ServerMissing);
        shell.Overlay.Should().Be(ShellOverlay.None, "kalit o'sha — sessiya saqlanadi, qayta kirish shart emas");
        shell.CurrentPage.Should().BeSameAs(page, "ochiq bo'lim joyida");
        shell.AddressText.Should().Contain(Typed).And.NotContain(Old);
        settingsPage.LocalUrl.Should().Be(Typed, "Sozlamalar (va telefon QR'i) yangi manzildan");
        File.LocalUrl.Should().Be(Typed);
        (await shell.Api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Should().NotBeNull();
    }

    [AvaloniaFact]
    public async Task Moved_server_is_found_at_start_without_the_server_missing_screen()
    {
        var settings = Saved();
        var shell = Shell(Connect(settings, Discovery(url => url == Moved)), settings);
        await shell.StartAsync();
        shell.Overlay.Should().Be(ShellOverlay.Login, "qidiruv topdi — «Server yo'q» ko'rinmaydi");
        shell.AddressText.Should().Contain(Moved).And.NotContain(Old);
        shell.Settings.LocalUrl.Should().Be(Moved);
        await SignInAsync(shell);
        shell.Navigate(V2Page.Settings);
        ((SettingsPageViewModel)shell.CurrentPage!).LocalUrl.Should().Be(Moved);
    }

    [AvaloniaFact]
    public async Task Find_button_on_the_server_missing_screen_reconnects()
    {
        var found = false;
        var settings = Saved();
        var shell = Shell(Connect(settings, Discovery(url => found && url == Moved)), settings);
        await shell.StartAsync();
        shell.Overlay.Should().Be(ShellOverlay.ServerMissing);

        found = true;
        await shell.AddressEditor.FindCommand.ExecuteAsync(null);
        await WaitAsync(() => shell.Overlay != ShellOverlay.ServerMissing);
        shell.Overlay.Should().Be(ShellOverlay.Login);
        shell.AddressText.Should().Contain(Moved);
    }

    [Fact]
    public async Task Address_check_needs_one_live_address_of_the_expected_server()
    {
        // O'rnatish, «Server yo'q» va Sozlamalar uchun umumiy tekshiruv
        (await AddressCheck.VerifyAsync(" ", null)).Problem.Should().Be(AddressProblem.Required);
        (await AddressCheck.VerifyAsync("ftp://192.0.2.23", null, http: Http)).Problem.Should().Be(AddressProblem.Invalid);
        (await AddressCheck.VerifyAsync(Typed + "/", " " + Global, _serverId, Http))
            .Should().Be(new AddressCheckResult(AddressProblem.None, Typed, Global, _serverId, LocalAlive: true, GlobalAlive: true));

        var oneAlive = await AddressCheck.VerifyAsync(Typed, "https://dead.example", _serverId, Http);
        oneAlive.Ok.Should().BeTrue("bittasi tirik bo'lishi yetarli (domen LAN ichidan ochilmasligi mumkin)");
        (oneAlive.Global, oneAlive.GlobalAlive).Should().Be(("https://dead.example", false));
        var dead = await AddressCheck.VerifyAsync("http://192.0.2.77:5000", null, _serverId, Http);
        dead.Problem.Should().Be(AddressProblem.Unreachable);
        dead.Error.Should().NotBeNullOrEmpty();

        var foreignLocal = await AddressCheck.VerifyAsync(Foreign, Global, _serverId, Http);
        (foreignLocal.Problem, foreignLocal.ForeignUrl).Should().Be((AddressProblem.OtherServer, Foreign));
        var foreignGlobal = await AddressCheck.VerifyAsync(Typed, Foreign, _serverId, Http);
        (foreignGlobal.Problem, foreignGlobal.ForeignUrl).Should().Be((AddressProblem.OtherServer, Foreign));
        (await AddressCheck.VerifyAsync(Typed, Foreign, null, Http)).Problem.Should().Be(AddressProblem.Differ);
        (await AddressCheck.VerifyAsync(OldVersion, null, null, Http)).Problem.Should().Be(AddressProblem.OldProtocol);
    }

    [Fact]
    public async Task Connection_addresses_changed_by_hand_take_effect_and_are_verified_again()
    {
        var requests = new List<(string Url, bool Keyed)>();
        var foreign = false;
        HttpClient Recorded(string url) => new(new Recording(url, requests,
            foreign && url == Typed ? new OtherServer() : _alive.Contains(url) ? _server.Server.CreateHandler() : new Dead()));
        int Keyed(string url) { lock (requests) return requests.Count(r => r.Url == url && r.Keyed); }
        using var connection = new ServerConnection(Old, null, _apiKey, _server.Clock, Recorded, new() { KnownServerId = _serverId });
        var routes = new List<ServerRoute>();
        connection.RouteChanged += routes.Add;
        await FluentActions.Awaiting(() => connection.RunAsync(c => c.HealthAsync())).Should().ThrowAsync<HttpRequestException>();

        FluentActions.Invoking(() => connection.SetAddresses(" ", null)).Should().Throw<ArgumentException>();
        connection.LocalUrl.Should().Be(Old, "bo'sh manzil qabul qilinmaydi — eskisi qoladi");

        connection.SetAddresses(Typed + "/", Global);
        routes.Should().Equal([ServerRoute.Local], "hub yangi manzil bilan qayta qurilsin");
        await connection.RunAsync(c => c.HealthAsync());
        (connection.LocalUrl, connection.GlobalUrl, connection.Route, connection.HubBaseUrl)
            .Should().Be((Typed, Global, ServerRoute.Local, Typed));
        Keyed(Typed).Should().Be(1);

        // Tekshirilganlar unutiladi: shu manzil endi boshqa server — kalit yuborilmaydi
        foreign = true;
        connection.SetAddresses(Typed, null);
        await FluentActions.Awaiting(() => connection.RunAsync(c => c.HealthAsync())).Should().ThrowAsync<ServerIdentityException>();
        Keyed(Typed).Should().Be(1);
        connection.GlobalUrl.Should().BeNull();
    }

    [Fact]
    public void Problems_have_texts_in_every_language()
    {
        foreach (var language in Enum.GetValues<UiLanguage>())
        {
            Strings.SetLanguage(language);
            foreach (var problem in Enum.GetValues<AddressProblem>().Where(p => p != AddressProblem.None))
                ServerAddressTexts.Problem(new AddressCheckResult(problem, ForeignUrl: Foreign, Error: "x")).Should().NotBeNullOrWhiteSpace();
            ServerAddressTexts.Problem(new AddressCheckResult(AddressProblem.OtherServer, ForeignUrl: Foreign)).Should().Contain(Foreign);
        }
    }

    private List<string> HubUrls()
    {
        lock (_hubUrls)
            return [.. _hubUrls];
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "kutilgan holat 30 s ichida bo'lmadi");
            await Task.Delay(50);
        }
    }

    private sealed class Dead : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
    }

    /// <summary>Vaqt — tizimniki, taymerlar hech qachon ishlamaydi (qobiqning orqa fon qayta urinishi to'xtab turadi).</summary>
    private sealed class TimersNeverFire : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Never();

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>So'rovlarni yozib boradi: qaysi manzil va kalit bilanmi.</summary>
    private sealed class Recording(string url, List<(string Url, bool Keyed)> log, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (log)
                log.Add((url, request.Headers.Contains(Api.ApiKeyHeader)));
            return base.SendAsync(request, ct);
        }
    }

    /// <summary>Eski server: health'da protokol yo'q.</summary>
    private sealed class WithoutProtocol : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new HealthResponse("ok", DateTimeOffset.UtcNow, "1"), options: Api.Json),
            });
    }

    /// <summary>Boshqa server: health javob beradi, lekin server ID boshqa.</summary>
    private sealed class OtherServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new HealthResponse("ok", DateTimeOffset.UtcNow, "1", Guid.NewGuid(), 5000, ApiV2.Protocol), options: Api.Json),
            });
    }
}
