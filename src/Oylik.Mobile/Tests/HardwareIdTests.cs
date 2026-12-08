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

        using var body = JsonDocument.Parse(wire.Bodies.Should().ContainSingle().Subject);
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

        _server.PairRequests.Should().HaveCount(3).And.OnlyContain(r => r.HardwareId == Expected);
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

    /// <summary>Server o'rnida: so'rov tanasini yozib, PairDevice javobini qaytaradi.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new PairDeviceResponse(Guid.NewGuid(), "t", FakeOylikApi.DemoInstallationId), options: Api.Json),
            };
        }
    }
}
