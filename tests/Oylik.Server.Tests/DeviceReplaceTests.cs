using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Server.V2;

namespace Oylik.Server.Tests;

/// <summary>
/// 0.3.5 (bitta telefon — bitta qator): telefon qayta bog'lanishi yangi qator ochmaydi — shu o'rnatmadagi o'sha qator qayta bog'lanadi
/// (yangi token — eskisi 401, nom, PairedAt; uzilgani faollashadi; Id o'sha), audit «Device · Rebound». Qator apparat identifikatori
/// (PairDeviceRequest.HardwareId; bir nechta — eng so'nggisi, qolgan faollari uziladi «Device · Replaced») yoki telefondagi eski token
/// (PreviousToken) bo'yicha; identifikator ustuvor. Eski token qatoriga identifikator yoziladi; telefon so'rovlaridagi X-Oylik-Hardware-Id
/// bo'sh qatorga bir marta yoziladi. Nom bo'yicha moslanmaydi; identifikatorsiz va tokensiz — yangi qator; boshqa o'rnatma (tokeni ham)
/// tegilmaydi; terminal qatori qayta bog'lanmaydi.
/// (X3): terminal qatorlari (agent yaratgan, eski bazadan ko'chirishdagi «Terminal (ko'chirilgan)») — DeviceDto.IsTerminal, /devices orqali
/// uzib bo'lmaydi (409).
/// </summary>
public sealed class DeviceReplaceTests : IDisposable
{
    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    private const string PhoneA = "0123456789abcdef0123456789abcdef";
    private const string PhoneB = "fedcba9876543210fedcba9876543210";

    private async Task<(HttpClient Phone, Guid DeviceId)> PairAsync(HttpClient desktop, Guid installationId, string name, string? hardwareId)
    {
        var (phone, id, _) = await PairWithTokenAsync(desktop, installationId, name, hardwareId);
        return (phone, id);
    }

    private async Task<(HttpClient Phone, Guid DeviceId, string Token)> PairWithTokenAsync(HttpClient desktop, Guid installationId, string name, string? hardwareId,
        string? previousToken = null)
    {
        var code = await _server.PairingCodeAsync(desktop, installationId);
        var res = await _server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, code, name, hardwareId, previousToken), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var body = (await res.Content.ReadFromJsonAsync<PairDeviceResponse>(Api.Json))!;
        return (_server.Bearer(body.DeviceToken), body.DeviceId, body.DeviceToken);
    }

    private Task<List<AuditRecord>> DeviceAuditAsync(Guid installation) =>
        DbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.InstallationId == installation && a.Entity == "Device").OrderBy(a => a.Id).ToListAsync());

    private Task<Dictionary<Guid, string?>> HardwareIdsAsync(Guid installation) =>
        DbAsync(db => db.Devices.AsNoTracking().Where(d => d.InstallationId == installation).ToDictionaryAsync(d => d.Id, d => d.HardwareId));

    private async Task<List<DeviceDto>> DevicesAsync(HttpClient desktop, Guid installationId) =>
        (await (await _server.AdminAsync(desktop, installationId)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!;

    private async Task<T> DbAsync<T>(Func<ServerDb, Task<T>> query)
    {
        using var scope = _server.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ServerDb>());
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient phone) => (await phone.GetAsync(Api.Routes.Employees)).StatusCode;

    [Fact]
    public async Task Pairing_again_from_the_same_phone_rebinds_its_own_row()
    {
        var (desktop, installation) = await _server.RegisterAsync();
        var (old, oldId) = await PairAsync(desktop, installation, "Qorovul-1", PhoneA);
        var (other, otherId) = await PairAsync(desktop, installation, "Qorovul-1", PhoneB); // boshqa telefon, bir xil nom
        var (legacy, legacyId) = await PairAsync(desktop, installation, "Qorovul-1", null); // eski ilova — identifikatorsiz
        (await DevicesAsync(desktop, installation)).Should().HaveCount(3).And.OnlyContain(d => d.IsActive && !d.IsTerminal);

        _server.Clock.Advance(TimeSpan.FromMinutes(1));
        var now = _server.Clock.GetUtcNow();
        var (fresh, freshId) = await PairAsync(desktop, installation, "Qorovul-1 (yangi)", PhoneA);

        freshId.Should().Be(oldId, "bitta telefon — bitta qator");
        (await StatusAsync(old)).Should().Be(HttpStatusCode.Unauthorized, "eski token yaroqsiz");
        (await StatusAsync(fresh), await StatusAsync(other), await StatusAsync(legacy))
            .Should().Be((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK), "boshqa telefon (shu nom) va identifikatorsiz tegilmaydi");
        var devices = await DevicesAsync(desktop, installation);
        devices.Should().HaveCount(3).And.OnlyContain(d => d.IsActive);
        devices.Single(d => d.Id == oldId).Should().Match<DeviceDto>(d => d.Name == "Qorovul-1 (yangi)" && d.PairedAt == now && d.LastSeenAt == now);
        (await HardwareIdsAsync(installation)).Should().BeEquivalentTo(new Dictionary<Guid, string?> { [oldId] = PhoneA, [otherId] = PhoneB, [legacyId] = null });
        (await DeviceAuditAsync(installation)).Should().ContainSingle().Which.Should().Match<AuditRecord>(a => a.EntityId == oldId && a.Field == "Rebound"
            && a.OldValue == "Qorovul-1" && a.NewValue == "Qorovul-1 (yangi)" && a.Comment == "shu telefondan qayta bog'lash" && a.Machine == "Qorovul-1 (yangi)"
            && a.At == now);

        // Uzilgan qator ham o'sha qator bo'lib qaytadi (faollashadi); nom o'zgarmasa — eski nom yozilmaydi
        (await (await _server.AdminAsync(desktop, installation)).PostAsync(Api.Routes.DeactivateDevice(oldId), null)).EnsureSuccessStatusCode();
        (await StatusAsync(fresh)).Should().Be(HttpStatusCode.Unauthorized);
        var (third, thirdId) = await PairAsync(desktop, installation, "Qorovul-1 (yangi)", PhoneA);
        thirdId.Should().Be(oldId);
        (await StatusAsync(third)).Should().Be(HttpStatusCode.OK);
        (await DevicesAsync(desktop, installation)).Should().HaveCount(3).And.OnlyContain(d => d.IsActive);
        (await DeviceAuditAsync(installation)).Last().Should().Match<AuditRecord>(a => a.EntityId == oldId && a.Field == "Rebound" && a.OldValue == null);
    }

    /// <summary>Avvalgi versiyalardan qolgan bir xil identifikatorli bir nechta qator — eng so'nggi bog'langani qayta bog'lanadi, qolgan faoli uziladi.</summary>
    [Fact]
    public async Task Several_rows_of_one_phone_collapse_to_the_latest()
    {
        var (desktop, installation) = await _server.RegisterAsync();
        var now = _server.Clock.GetUtcNow();
        var (older, newer) = (Guid.NewGuid(), Guid.NewGuid());
        await DbAsync(db =>
        {
            db.Devices.Add(new Device { Id = older, InstallationId = installation, Name = "Sinov eski", TokenHash = "sinov-1", PairedAt = now.AddDays(-2), IsActive = true, HardwareId = PhoneA });
            db.Devices.Add(new Device { Id = newer, InstallationId = installation, Name = "Sinov yangiroq", TokenHash = "sinov-2", PairedAt = now.AddDays(-1), IsActive = false, HardwareId = PhoneA });
            return db.SaveChangesAsync();
        });

        var (phone, id) = await PairAsync(desktop, installation, "Qorovul-1", PhoneA);

        id.Should().Be(newer, "eng so'nggi bog'langani (nofaol bo'lsa ham)");
        var devices = (await DevicesAsync(desktop, installation)).ToDictionary(d => d.Id);
        (devices[older].IsActive, devices[newer].IsActive).Should().Be((false, true));
        (await DeviceAuditAsync(installation)).Select(a => (a.EntityId, a.Field)).Should().BeEquivalentTo([(older, "Replaced"), (newer, "Rebound")]);
    }

    /// <summary>
    /// PreviousToken: eski ilovada (identifikatorsiz) bog'langan qator o'sha bo'lib qoladi va identifikator yoziladi; boshqa o'rnatmaning
    /// tokeni — yangi qator; identifikator ustuvor (eski token qatori — shu telefonning boshqa qatori — uziladi, identifikator unga
    /// yozilmaydi); terminal qatori hech qachon qayta bog'lanmaydi.
    /// </summary>
    [Fact]
    public async Task Previous_token_rebinds_the_old_row_and_fills_its_hardware_id()
    {
        var (desktop, a) = await _server.RegisterAsync("A korxona");
        var (desktopB, b) = await _server.RegisterAsync("B korxona");
        var (legacy, legacyId, legacyToken) = await PairWithTokenAsync(desktop, a, "Qorovul-1", null);
        var (phone, phoneId, _) = await PairWithTokenAsync(desktop, a, "Qorovul-1", PhoneA, legacyToken);
        phoneId.Should().Be(legacyId);
        (await StatusAsync(legacy), await StatusAsync(phone)).Should().Be((HttpStatusCode.Unauthorized, HttpStatusCode.OK));
        (await HardwareIdsAsync(a)).Should().BeEquivalentTo(new Dictionary<Guid, string?> { [legacyId] = PhoneA });

        // Boshqa o'rnatmaning tokeni hisobga olinmaydi — A da yangi qator, B dagisi tegilmaydi
        var (inB, inBId, inBToken) = await PairWithTokenAsync(desktopB, b, "Qorovul-B", null);
        var (second, secondId, _) = await PairWithTokenAsync(desktop, a, "Qorovul-2", null, inBToken);
        secondId.Should().NotBe(inBId);
        (await StatusAsync(inB), await StatusAsync(second)).Should().Be((HttpStatusCode.OK, HttpStatusCode.OK));
        (await DevicesAsync(desktopB, b)).Should().ContainSingle().Which.Should().Match<DeviceDto>(d => d.Id == inBId && d.IsActive && d.Name == "Qorovul-B");

        // Ustuvorlik: identifikator qatori qayta bog'lanadi; eski token qatori uziladi va identifikator olmaydi
        var (_, hardwareRowId, _) = await PairWithTokenAsync(desktop, a, "Qorovul-3", PhoneB);
        var (tokenRow, tokenRowId, tokenRowToken) = await PairWithTokenAsync(desktop, a, "Qorovul-4", null);
        var (both, bothId, _) = await PairWithTokenAsync(desktop, a, "Qorovul-3", PhoneB, tokenRowToken);
        bothId.Should().Be(hardwareRowId);
        (await StatusAsync(both), await StatusAsync(tokenRow)).Should().Be((HttpStatusCode.OK, HttpStatusCode.Unauthorized));
        (await DevicesAsync(desktop, a)).Single(d => d.Id == tokenRowId).IsActive.Should().BeFalse();
        (await HardwareIdsAsync(a))[tokenRowId].Should().BeNull();
        (await DeviceAuditAsync(a)).Should().Contain(x => x.EntityId == tokenRowId && x.Field == "Replaced");

        // Terminal qatori (identifikatori bo'lsa ham) qayta bog'lanmaydi — yangi qator
        var terminalId = Guid.NewGuid();
        await DbAsync(db =>
        {
            db.Devices.Add(new Device { Id = terminalId, InstallationId = a, Name = "Kirish", TokenHash = TerminalDevices.TokenHashOf(a, terminalId),
                PairedAt = _server.Clock.GetUtcNow(), IsActive = true, HardwareId = "0000aaaa0000aaaa" });
            return db.SaveChangesAsync();
        });
        var (_, newId, _) = await PairWithTokenAsync(desktop, a, "Qorovul-5", "0000aaaa0000aaaa");
        newId.Should().NotBe(terminalId);
        var terminal = await DbAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.InstallationId == a && d.Id == terminalId));
        (terminal.Name, terminal.IsActive, terminal.TokenHash).Should().Be(("Kirish", true, TerminalDevices.TokenHashOf(a, terminalId)));

        // Identifikator faqat terminal qatorida — eski token qatori qayta bog'lanadi, lekin identifikatorni olmaydi (o'rnatmada takror bo'lmasin)
        var terminal2Id = Guid.NewGuid();
        await DbAsync(db =>
        {
            db.Devices.Add(new Device { Id = terminal2Id, InstallationId = a, Name = "Chiqish", TokenHash = TerminalDevices.TokenHashOf(a, terminal2Id),
                PairedAt = _server.Clock.GetUtcNow(), IsActive = true, HardwareId = "0000bbbb0000bbbb" });
            return db.SaveChangesAsync();
        });
        var (_, sixthId, sixthToken) = await PairWithTokenAsync(desktop, a, "Qorovul-6", null);
        var (_, reboundId, _) = await PairWithTokenAsync(desktop, a, "Qorovul-6", "0000bbbb0000bbbb", sixthToken);
        reboundId.Should().Be(sixthId);
        (await HardwareIdsAsync(a))[sixthId].Should().BeNull("shu identifikator terminal qatorida bor");
    }

    /// <summary>Telefon so'rovidagi X-Oylik-Hardware-Id — bo'sh qatorga bir marta (to'g'ri qiymat, o'rnatmada boshqa qatorda yo'q); yozilgani almashmaydi.</summary>
    [Fact]
    public async Task Hardware_id_header_fills_an_empty_row_once()
    {
        var (desktop, installation) = await _server.RegisterAsync();
        var (first, firstId) = await PairAsync(desktop, installation, "Qorovul-1", null);
        var (second, secondId) = await PairAsync(desktop, installation, "Qorovul-2", null);
        var (third, thirdId) = await PairAsync(desktop, installation, "Qorovul-3", PhoneB);
        async Task GetAsync(HttpClient phone, string value)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api.Routes.Employees);
            request.Headers.Add(Api.HardwareIdHeader, value);
            (await phone.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await GetAsync(first, PhoneA.ToUpperInvariant());
        (await HardwareIdsAsync(installation))[firstId].Should().BeNull("noto'g'ri qiymat yozilmaydi");
        await GetAsync(first, PhoneA);
        await GetAsync(second, PhoneA);
        await GetAsync(third, PhoneA);
        await GetAsync(first, "00112233445566778899aabbccddeeff");
        (await HardwareIdsAsync(installation)).Should().BeEquivalentTo(new Dictionary<Guid, string?>
        {
            [firstId] = PhoneA, [secondId] = null, [thirdId] = PhoneB,
        }, "bo'sh qatorga bir marta; band qiymat boshqa qatorga yozilmaydi; yozilgani almashmaydi");

        var (again, againId) = await PairAsync(desktop, installation, "Qorovul-1", PhoneA);
        againId.Should().Be(firstId, "keyingi qayta bog'lash shu qatorni topadi");
        (await StatusAsync(first), await StatusAsync(again)).Should().Be((HttpStatusCode.Unauthorized, HttpStatusCode.OK));
    }

    [Fact]
    public async Task Missing_or_invalid_hardware_id_and_other_installations_are_not_touched()
    {
        var (desktopA, a) = await _server.RegisterAsync("A korxona");
        var (desktopB, b) = await _server.RegisterAsync("B korxona");
        var (phoneA, phoneAId) = await PairAsync(desktopA, a, "Qorovul-1", PhoneA);
        var (noId, _) = await PairAsync(desktopA, a, "Qorovul-2", null);

        // Identifikatorsiz va tokensiz qayta bog'lash — yangi qator, eskisi ham, boshqasi ham uzilmaydi
        await PairAsync(desktopA, a, "Qorovul-2", null);
        // Noto'g'ri qiymat (katta harf, bo'shliq, uzun, hex emas) — saqlanmaydi, hech narsa uzilmaydi
        var invalid = new[] { PhoneA.ToUpperInvariant(), " " + PhoneA, new string('a', Device.HardwareIdMaxLength + 1), "android-id-0123456789", "" };
        var invalidIds = new List<Guid>();
        foreach (var value in invalid)
            invalidIds.Add((await PairAsync(desktopA, a, "Sinov telefon", value)).DeviceId);
        (await StatusAsync(phoneA), await StatusAsync(noId)).Should().Be((HttpStatusCode.OK, HttpStatusCode.OK));
        (await DbAsync(db => db.Devices.AsNoTracking().Where(d => invalidIds.Contains(d.Id)).Select(d => d.HardwareId).ToListAsync()))
            .Should().HaveCount(invalid.Length).And.OnlyContain(h => h == null, "noto'g'ri identifikator yozilmaydi");
        invalidIds.Should().OnlyHaveUniqueItems().And.NotContain(phoneAId);
        Endpoints.ValidMachineId(new string('a', Device.HardwareIdMaxLength)).Should().NotBeNull("64 belgi — chegara");

        // Shu telefon boshqa o'rnatmaga bog'lanadi — A'dagi qurilmasi tegilmaydi; B ichida o'z qatorini qayta bog'laydi
        var (phoneB1, phoneB1Id) = await PairAsync(desktopB, b, "Qorovul-1", PhoneA);
        phoneB1Id.Should().NotBe(phoneAId);
        (await StatusAsync(phoneA), await StatusAsync(phoneB1)).Should().Be((HttpStatusCode.OK, HttpStatusCode.OK));
        var (phoneB2, phoneB2Id) = await PairAsync(desktopB, b, "Qorovul-1", PhoneA);
        phoneB2Id.Should().Be(phoneB1Id);
        (await StatusAsync(phoneA), await StatusAsync(phoneB1), await StatusAsync(phoneB2))
            .Should().Be((HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.OK));
        (await DevicesAsync(desktopA, a)).Should().OnlyContain(d => d.IsActive, "A o'rnatmasida hech narsa uzilmadi");
        (await DevicesAsync(desktopB, b)).Should().ContainSingle().Which.IsActive.Should().BeTrue();
        (await DbAsync(db => db.AuditLog.AsNoTracking().CountAsync(x => x.InstallationId == a && x.Entity == "Device"))).Should().Be(0);
    }

    [Fact]
    public async Task Terminal_rows_are_flagged_and_cannot_be_deactivated_as_phones()
    {
        var (desktop, installation) = await _server.RegisterAsync();
        var (phone, phoneId) = await PairAsync(desktop, installation, "Qorovul-1", PhoneA);
        Guid migrated = Guid.NewGuid(), retired = Guid.NewGuid();
        await DbAsync(async db =>
        {
            var now = _server.Clock.GetUtcNow();
            db.Devices.Add(new Device // eski bazadan ko'chirishdagi voqea manbasi (LegacyImportEndpoints bilan bir xil qator)
            {
                Id = migrated, InstallationId = installation, Name = LegacyImportEndpoints.MigratedTerminalName,
                TokenHash = TerminalDevices.TokenHashOf(installation, migrated), PairedAt = now,
            });
            db.Devices.Add(new Device // ilgari /devices orqali «uzilgan» terminal qatori — o'zgarmaydi
            {
                Id = retired, InstallationId = installation, Name = "Kirish", TokenHash = TerminalDevices.TokenHashOf(installation, retired),
                PairedAt = now, IsActive = false,
            });
            return await db.SaveChangesAsync();
        });

        var devices = (await DevicesAsync(desktop, installation)).ToDictionary(d => d.Id);
        (devices[phoneId].IsTerminal, devices[migrated].IsTerminal, devices[retired].IsTerminal).Should().Be((false, true, true));
        devices[migrated].Name.Should().Be(LegacyImportEndpoints.MigratedTerminalName, "nomi (Davomat manbasi) o'zgarmaydi");

        var admin = await _server.AdminAsync(desktop, installation);
        foreach (var id in new[] { migrated, retired })
        {
            var res = await admin.PostAsync(Api.Routes.DeactivateDevice(id), null);
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            problem.RootElement.GetProperty("title").GetString().Should().Be(Endpoints.TerminalNotDeactivatable);
        }
        devices = (await DevicesAsync(desktop, installation)).ToDictionary(d => d.Id);
        (devices[migrated].IsActive, devices[retired].IsActive).Should().Be((true, false), "terminal qatorlari o'zgarmaydi");
        (await DbAsync(db => db.AuditLog.AsNoTracking().CountAsync(a => a.InstallationId == installation && a.Entity == "Device")))
            .Should().Be(0, "rad etilgan uzish audit yozmaydi");

        var dto = (await (await admin.PostAsync(Api.Routes.DeactivateDevice(phoneId), null)).Content.ReadFromJsonAsync<DeviceDto>(Api.Json))!;
        (dto.IsActive, dto.IsTerminal).Should().Be((false, false), "telefon — avvalgidek uziladi");
        (await StatusAsync(phone)).Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// 0.3.5: telefonni uzish auditga yoziladi — «Device · Deactivated», kim (login), qaysi kompyuterdan; faqat haqiqatda faoldan
    /// uzilganda (takror bosish ikkinchi yozuv bermaydi). Boshqa o'rnatmaning telefoni — 404, audit yo'q.
    /// </summary>
    [Fact]
    public async Task Deactivating_a_phone_is_audited_once_with_the_user()
    {
        var (desktop, installation) = await _server.RegisterAsync();
        var (phone, phoneId) = await PairAsync(desktop, installation, "Qorovul-1 (eski)", PhoneA);
        var (_, otherId) = await PairAsync(desktop, installation, "Qorovul-2", PhoneB);
        var admin = await _server.AdminAsync(desktop, installation);
        _server.Clock.Advance(TimeSpan.FromMinutes(5));
        var at = _server.Clock.GetUtcNow();

        var first = await admin.PostAsync(Api.Routes.DeactivateDevice(phoneId), null);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        (await first.Content.ReadFromJsonAsync<DeviceDto>(Api.Json))!.IsActive.Should().BeFalse();
        (await StatusAsync(phone)).Should().Be(HttpStatusCode.Unauthorized);

        _server.Clock.Advance(TimeSpan.FromMinutes(1));
        var again = await admin.PostAsync(Api.Routes.DeactivateDevice(phoneId), null);
        again.StatusCode.Should().Be(HttpStatusCode.OK, "takror bosish — xato emas");
        (await again.Content.ReadFromJsonAsync<DeviceDto>(Api.Json))!.IsActive.Should().BeFalse();

        var (otherDesktop, otherInstallation) = await _server.RegisterAsync("Boshqa korxona");
        (await (await _server.AdminAsync(otherDesktop, otherInstallation)).PostAsync(Api.Routes.DeactivateDevice(otherId), null))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "boshqa o'rnatmaning telefoni");

        var audit = await DbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Entity == "Device").ToListAsync());
        var record = audit.Should().ContainSingle("takror bosish va boshqa o'rnatma yozuv bermaydi").Subject;
        record.Should().Match<AuditRecord>(a => a.InstallationId == installation && a.EntityId == phoneId && a.Field == "Deactivated"
            && a.OldValue == null && a.NewValue == "Qorovul-1 (eski)" && a.UserLogin == "admin" && a.UserId != null
            && a.Machine != null && a.Machine.Length > 0 && a.At == at);
        (await DevicesAsync(desktop, installation)).Single(d => d.Id == otherId).IsActive.Should().BeTrue();
    }
}
