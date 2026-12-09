using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Oylik.Contracts;
using Oylik.Mobile.Logic;
using Oylik.Mobile.Logic.Data;
using Oylik.Mobile.Logic.Sync;
using static Oylik.Mobile.Tests.TestClock;

namespace Oylik.Mobile.Tests;

/// <summary>
/// 0.3.5: qayta o'rnatish / «qayta bog'lash» desktop «Telefonlar»ida ikkinchi «Qorovul-1» yaratmasin — PairDevice so'rovida telefonning
/// doimiy, xeshlangan identifikatori (HardwareId); server shu o'rnatmada shu identifikatorli eski faol telefonni uzadi.
/// Xom ANDROID_ID serverga, logga va sozlamaga ketmaydi.
/// </summary>
public sealed class HardwareIdTests : IAsyncLifetime
{
    private const string Global = "https://oylik.example.uz";
    private const string Raw = "0123456789abcdef"; // sintetik ANDROID_ID

    /// <summary>SHA-256("Oylik.Phone:" + Raw), kichik hex, birinchi 32 — mustaqil hisoblangan (python hashlib).</summary>
    private const string Expected = "69b1788cafce58bfd0f0fb06aa22c1da";

    private readonly TempDb _db = new();
    private readonly TestClock _clock = new(At(2026, 12, 8, 9, 0));
    private readonly MemoryTokenStore _tokens = new();
    private FakeOylikApi _server = null!;
    private SyncEngine _sync = null!;

    private LocalStore Store => _db.Store;

    public Task InitializeAsync()
    {
        _server = new FakeOylikApi(_clock).SeedDemo();
        _sync = new SyncEngine(Store, _server, _tokens, _clock);
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private sealed class Phone(Func<string?> raw) : IDeviceIdSource
    {
        public string? GetRawId() => raw();
    }

    private PairingService Pairing(IDeviceIdSource? phone) => new(Store, _server, _tokens, _sync, phone);

    private Task<string?> PairAsync(IDeviceIdSource? phone, string code = "482913") =>
        Pairing(phone).PairAsync(Global, FakeOylikApi.DemoInstallationId, code, "Qorovul-1", syncNow: false);

    // ---------- Identifikator ----------

    [Fact]
    public void Id_is_stable_32_lowercase_hex_and_not_the_raw_value()
    {
        var id = HardwareId.From(Raw);
        id.Should().Be(HardwareId.From(Raw)).And.MatchRegex("^[0-9a-f]{32}$");
        id.Should().NotContainEquivalentOf(Raw);
    }

    [Fact]
    public void Algorithm_is_pinned_so_an_updated_app_is_still_recognized()
    {
        // O'zgarsa — yangilangan ilova qayta bog'langanda server eski yozuvni tanimaydi, dublikat qaytadi.
        HardwareId.From(Raw).Should().Be(Expected);
        HardwareId.From("fedcba9876543210").Should().Be("8452fd106ef143e15bfe6608b4dd66b7", "boshqa telefon — boshqa identifikator");
    }

    [Theory]
    [InlineData(" 0123456789abcdef")]
    [InlineData("0123456789ABCDEF")]
    [InlineData("0123456789AbCdEf\n")]
    public void Case_and_whitespace_of_the_raw_value_do_not_matter(string spelling) =>
        HardwareId.From(spelling).Should().Be(Expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Missing_raw_value_gives_no_id(string? raw)
    {
        HardwareId.From(raw).Should().BeNull();
        HardwareId.Read(new Phone(() => raw)).Should().BeNull();
    }

    // ---------- So'rovda ----------

    [Fact]
    public async Task Pair_request_body_carries_the_hashed_id_not_the_raw_value()
    {
        var wire = new CapturingHandler();
        var api = new HttpOylikApi(new HttpClient(wire));
        var pairing = new PairingService(Store, api, _tokens, new SyncEngine(Store, api, _tokens, _clock), new Phone(() => Raw));

        (await pairing.PairAsync(Global, FakeOylikApi.DemoInstallationId, "482913", "Qorovul-1", syncNow: false)).Should().BeNull();

        using var body = JsonDocument.Parse(wire.Requests.Should().ContainSingle().Subject.Body);
        body.RootElement.GetProperty("hardwareId").GetString().Should().Be(Expected);
        body.RootElement.GetRawText().Should().NotContainEquivalentOf(Raw);
    }

    [Fact]
    public async Task Repair_and_reinstall_send_the_same_id()
    {
        var phone = new Phone(() => Raw);
        (await PairAsync(phone)).Should().BeNull();
        await Pairing(phone).UnpairAsync();
        (await PairAsync(phone, "627085")).Should().BeNull("«qayta bog'lash»");

        // Qayta o'rnatish: yangi baza va token, o'sha telefon
        await using var reinstalled = new TempDb();
        var tokens = new MemoryTokenStore();
        var sync = new SyncEngine(reinstalled.Store, _server, tokens, _clock);
        (await new PairingService(reinstalled.Store, _server, tokens, sync, phone)
            .PairAsync(Global, FakeOylikApi.DemoInstallationId, "531642", "Qorovul-1", syncNow: false)).Should().BeNull();

        _server.PairRequests.Should().HaveCount(3).And.OnlyContain(r => r.HardwareId == Expected)
            .And.OnlyContain(r => r.PreviousToken == null, "uzish tokenni o'chiradi, qayta o'rnatishda token yo'q — server HardwareId bo'yicha topadi");
    }

    [Theory]
    [InlineData("manba yo'q")]
    [InlineData("null")]
    [InlineData("xato")]
    public async Task Unknown_id_is_sent_as_null_and_pairing_still_works(string kind)
    {
        IDeviceIdSource? phone = kind switch
        {
            "null" => new Phone(() => null),
            "xato" => new Phone(() => throw new InvalidOperationException("ruxsat yo'q")),
            _ => null,
        };
        (await PairAsync(phone)).Should().BeNull();
        (await Store.GetSettingsAsync()).IsPaired.Should().BeTrue();
        _server.PairRequests.Should().ContainSingle().Which.HardwareId.Should().BeNull();
    }

    [Fact]
    public async Task Raw_value_is_not_logged_or_stored()
    {
        var log = new List<string>();
        var previous = Diag.Sink;
        Diag.Sink = m => { lock (log) log.Add(m); };
        try
        {
            (await PairAsync(new Phone(() => Raw))).Should().BeNull();
        }
        finally
        {
            Diag.Sink = previous;
        }

        lock (log)
        {
            log.Should().Contain("pair: qurilma identifikatori bor");
            log.Should().NotContain(l => l.Contains(Raw, StringComparison.OrdinalIgnoreCase));
        }
        JsonSerializer.Serialize(await Store.GetSettingsAsync()).Should().NotContainEquivalentOf(Raw);
    }

    // ---------- Eski token (PreviousToken) ----------

    private async Task<string> PairedTokenAsync(IDeviceIdSource? phone)
    {
        (await PairAsync(phone)).Should().BeNull();
        return (await _tokens.GetAsync())!;
    }

    /// <summary>Qo'lda (InstallationId'siz) bog'lash — telefon allaqachon bog'langan bo'lsa ham so'rov ketadi (token saqlangan holat).</summary>
    private Task<string?> PairManualAsync(IDeviceIdSource? phone, string server = Global, string code = "627085") =>
        Pairing(phone).PairAsync(server, null, code, "Qorovul-1", syncNow: false);

    [Fact]
    public async Task Stored_token_goes_out_as_previous_token_and_is_replaced()
    {
        var phone = new Phone(() => Raw);
        var old = await PairedTokenAsync(phone);
        var device = (await Store.GetSettingsAsync()).DeviceId;

        (await PairManualAsync(phone)).Should().BeNull();

        _server.PairRequests.Should().HaveCount(2);
        _server.PairRequests[0].PreviousToken.Should().BeNull("birinchi bog'lash — telefonda token yo'q");
        _server.PairRequests[1].PreviousToken.Should().Be(old);
        _server.PairRequests[1].HardwareId.Should().Be(Expected);
        var fresh = await _tokens.GetAsync();
        fresh.Should().NotBeNullOrEmpty().And.NotBe(old, "yangi token eskisining o'rniga saqlanadi");
        _server.IsActiveToken(old).Should().BeFalse();
        (await Store.GetSettingsAsync()).DeviceId.Should().Be(device, "bitta telefon — bitta qator");
    }

    [Theory]
    [InlineData("boshqa server")]
    [InlineData("boshqa o'rnatma")]
    public async Task Stored_token_is_not_sent_to_another_server_or_installation(string target)
    {
        var phone = new Phone(() => Raw);
        await PairedTokenAsync(phone);

        var err = target == "boshqa server"
            ? await PairManualAsync(phone, "https://boshqa.example.uz")
            : await Pairing(phone).PairAsync(Global, Guid.NewGuid(), "627085", "Qorovul-1", syncNow: false);

        err.Should().BeNull();
        _server.PairRequests.Should().HaveCount(2).And.OnlyContain(r => r.PreviousToken == null, "token — egalik isboti, begona manzilga ketmaydi");
    }

    [Fact]
    public async Task Tokens_and_raw_id_never_reach_logs_or_error_messages()
    {
        var phone = new Phone(() => Raw);
        var log = new List<string>();
        var errors = new List<string>();
        var previous = Diag.Sink;
        Diag.Sink = m => { lock (log) log.Add(m); };
        string old, fresh;
        try
        {
            old = await PairedTokenAsync(phone);
            foreach (var code in new[] { "429429", "409409", "000000" })
                errors.Add((await PairManualAsync(phone, code: code)).Should().NotBeNull().And.Subject!);
            (await PairManualAsync(phone)).Should().BeNull();
            fresh = (await _tokens.GetAsync())!;
        }
        finally
        {
            Diag.Sink = previous;
        }

        _server.PairRequests.Skip(1).Should().OnlyContain(r => r.PreviousToken == old, "xato urinishlarda ham eski token ketgan — tekshiruv ma'noli");
        string[] secrets = [old, fresh, Raw];
        lock (log)
        {
            log.Should().Contain(l => l.Contains("eski token bor"));
            log.Concat(errors).Should().NotContain(l => secrets.Any(s => l.Contains(s, StringComparison.OrdinalIgnoreCase)));
        }
    }

    // ---------- Sarlavha: har Bearer so'rovda ----------

    private static readonly int BearerEndpoints =
        typeof(IOylikApi).GetMethods().Count(m => m.GetParameters().Any(p => p.ParameterType == typeof(ApiSession)));

    private static async Task<List<Sent>> CallEveryEndpointAsync(IDeviceIdSource? phone)
    {
        var wire = new CapturingHandler();
        IOylikApi api = new HttpOylikApi(new HttpClient(wire), phone);
        var session = new ApiSession(Global, "bearer-token");
        await api.HealthAsync(Global);
        await api.PairAsync(Global, new PairDeviceRequest(null, "482913", "Qorovul-1", Expected));
        await api.GetEmployeesAsync(session, null);
        await api.PostEventsAsync(session, []);
        await api.VoidEventAsync(session, Guid.NewGuid(), new VoidEventRequest("xato bosildi"));
        await api.GetEventsAsync(session, 0, 10);
        wire.Requests.Count(r => r.Bearer).Should().Be(BearerEndpoints, "IOylikApi'ning har Bearer endpointi chaqirildi");
        return wire.Requests;
    }

    [Fact]
    public async Task Every_bearer_request_carries_the_hardware_id_header_others_do_not()
    {
        var sent = await CallEveryEndpointAsync(new Phone(() => Raw));

        sent.Where(r => r.Bearer).Should().OnlyContain(r => r.HardwareIds.SequenceEqual(new[] { Expected }));
        sent.Where(r => !r.Bearer).Should().HaveCount(2).And.OnlyContain(r => r.HardwareIds.Length == 0, "health va pair — tokensiz");
        sent.Should().OnlyContain(r => !r.Text.Contains(Raw, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("manba yo'q")]
    [InlineData("null")]
    public async Task Without_an_id_no_header_is_sent(string kind)
    {
        var sent = await CallEveryEndpointAsync(kind == "null" ? new Phone(() => null) : null);
        sent.Should().OnlyContain(r => r.HardwareIds.Length == 0);
    }

    /// <param name="Text">Sarlavhalar + tana (xom qiymat qidirish uchun).</param>
    private sealed record Sent(string Path, bool Bearer, string[] HardwareIds, string Body, string Text);

    /// <summary>Server o'rnida: so'rovni yozib oladi, endpoint shakliga mos bo'sh javob qaytaradi.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var ids = request.Headers.TryGetValues(Api.HardwareIdHeader, out var values) ? values.ToArray() : [];
            Requests.Add(new Sent(path, request.Headers.Authorization is not null, ids, body, request.Headers + body));
            object reply = path == Api.Routes.PairDevice ? new PairDeviceResponse(Guid.NewGuid(), "t", FakeOylikApi.DemoInstallationId)
                : path == Api.Routes.Employees ? Array.Empty<EmployeeDto>()
                : new { };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply, reply.GetType(), options: Api.Json) };
        }
    }
}
