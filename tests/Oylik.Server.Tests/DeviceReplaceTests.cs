using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Server.V2;

namespace Oylik.Server.Tests;

/// <summary>
/// 0.3.5 (X2): telefon qayta bog'lanishi — shu o'rnatmada shu apparat identifikatorli (PairDeviceRequest.HardwareId) faol qurilma uziladi
/// («Uzish» bilan bir xil: token 401, IsActive=false), audit «Device · Replaced». Nom bo'yicha moslanmaydi; identifikatorsiz — hech narsa
/// uzilmaydi; boshqa o'rnatma tegilmaydi.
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
        var code = await _server.PairingCodeAsync(desktop, installationId);
        var res = await _server.CreateClient().PostAsJsonAsync(Api.Routes.PairDevice, new PairDeviceRequest(installationId, code, name, hardwareId), Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var body = (await res.Content.ReadFromJsonAsync<PairDeviceResponse>(Api.Json))!;
        return (_server.Bearer(body.DeviceToken), body.DeviceId);
    }

    private async Task<List<DeviceDto>> DevicesAsync(HttpClient desktop, Guid installationId) =>
        (await (await _server.AdminAsync(desktop, installationId)).GetFromJsonAsync<List<DeviceDto>>(Api.Routes.Devices, Api.Json))!;

    private async Task<T> DbAsync<T>(Func<ServerDb, Task<T>> query)
    {
        using var scope = _server.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ServerDb>());
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient phone) => (await phone.GetAsync(Api.Routes.Employees)).StatusCode;

    [Fact]
    public async Task Pairing_again_from_the_same_phone_disconnects_its_old_device_only()
    {
        var (desktop, installation) = await _server.RegisterAsync();
        var (old, oldId) = await PairAsync(desktop, installation, "Qorovul-1", PhoneA);
        var (other, otherId) = await PairAsync(desktop, installation, "Qorovul-1", PhoneB); // boshqa telefon, bir xil nom
        var (legacy, legacyId) = await PairAsync(desktop, installation, "Qorovul-1", null); // eski ilova — identifikatorsiz
        (await DevicesAsync(desktop, installation)).Should().HaveCount(3).And.OnlyContain(d => d.IsActive && !d.IsTerminal);

        _server.Clock.Advance(TimeSpan.FromMinutes(1));
        var (fresh, freshId) = await PairAsync(desktop, installation, "Qorovul-1 (yangi)", PhoneA);

        (await StatusAsync(old)).Should().Be(HttpStatusCode.Unauthorized, "eski token yaroqsiz");
        (await StatusAsync(fresh), await StatusAsync(other), await StatusAsync(legacy))
            .Should().Be((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK), "boshqa telefon (shu nom) va identifikatorsiz tegilmaydi");
        var devices = (await DevicesAsync(desktop, installation)).ToDictionary(d => d.Id);
        (devices[oldId].IsActive, devices[otherId].IsActive, devices[legacyId].IsActive, devices[freshId].IsActive)
            .Should().Be((false, true, true, true));

        var stored = await DbAsync(db => db.Devices.AsNoTracking().Where(d => d.InstallationId == installation).ToDictionaryAsync(d => d.Id, d => d.HardwareId));
        (stored[freshId], stored[oldId], stored[otherId], stored[legacyId]).Should().Be((PhoneA, PhoneA, PhoneB, null));
        var audit = await DbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.InstallationId == installation && a.Entity == "Device").ToListAsync());
        audit.Should().ContainSingle().Which.Should().Match<AuditRecord>(a => a.EntityId == oldId && a.Field == "Replaced" && a.NewValue == "Qorovul-1"
            && a.Comment == "shu telefondan qayta bog'lash" && a.Machine == "Qorovul-1 (yangi)" && a.At == _server.Clock.GetUtcNow());

        // Yana shu telefondan — endi «yangi» uziladi; allaqachon uzilgan eskisi qayta yozilmaydi
        var (third, thirdId) = await PairAsync(desktop, installation, "Qorovul-1", PhoneA);
        (await StatusAsync(fresh), await StatusAsync(third)).Should().Be((HttpStatusCode.Unauthorized, HttpStatusCode.OK));
        (await DbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.InstallationId == installation && a.Entity == "Device")
                .Select(a => a.EntityId).ToListAsync()))
            .Should().BeEquivalentTo([oldId, freshId]);
        (await DevicesAsync(desktop, installation)).Where(d => d.IsActive).Select(d => d.Id).Should().BeEquivalentTo([otherId, legacyId, thirdId]);
    }

    [Fact]
    public async Task Missing_or_invalid_hardware_id_and_other_installations_are_not_touched()
    {
        var (desktopA, a) = await _server.RegisterAsync("A korxona");
        var (desktopB, b) = await _server.RegisterAsync("B korxona");
        var (phoneA, phoneAId) = await PairAsync(desktopA, a, "Qorovul-1", PhoneA);
        var (noId, _) = await PairAsync(desktopA, a, "Qorovul-2", null);

        // Identifikatorsiz qayta bog'lash — identifikatorsiz eskisi ham, boshqasi ham uzilmaydi
        await PairAsync(desktopA, a, "Qorovul-2", null);
        // Noto'g'ri qiymat (katta harf, bo'shliq, uzun, hex emas) — saqlanmaydi, hech narsa uzilmaydi
        var invalid = new[] { PhoneA.ToUpperInvariant(), " " + PhoneA, new string('a', Device.HardwareIdMaxLength + 1), "android-id-0123456789", "" };
        var invalidIds = new List<Guid>();
        foreach (var value in invalid)
            invalidIds.Add((await PairAsync(desktopA, a, "Sinov telefon", value)).DeviceId);
        (await StatusAsync(phoneA), await StatusAsync(noId)).Should().Be((HttpStatusCode.OK, HttpStatusCode.OK));
        (await DbAsync(db => db.Devices.AsNoTracking().Where(d => invalidIds.Contains(d.Id)).Select(d => d.HardwareId).ToListAsync()))
            .Should().HaveCount(invalid.Length).And.OnlyContain(h => h == null, "noto'g'ri identifikator yozilmaydi");
        Endpoints.ValidMachineId(new string('a', Device.HardwareIdMaxLength)).Should().NotBeNull("64 belgi — chegara");

        // Shu telefon boshqa o'rnatmaga bog'lanadi — A'dagi qurilmasi tegilmaydi; B ichida o'zinikini almashtiradi
        var (phoneB1, phoneB1Id) = await PairAsync(desktopB, b, "Qorovul-1", PhoneA);
        (await StatusAsync(phoneA), await StatusAsync(phoneB1)).Should().Be((HttpStatusCode.OK, HttpStatusCode.OK));
        var (phoneB2, _) = await PairAsync(desktopB, b, "Qorovul-1", PhoneA);
        (await StatusAsync(phoneA), await StatusAsync(phoneB1), await StatusAsync(phoneB2))
            .Should().Be((HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.OK));
        (await DevicesAsync(desktopA, a)).Should().OnlyContain(d => d.IsActive, "A o'rnatmasida hech narsa uzilmadi");
        (await DevicesAsync(desktopB, b)).Single(d => d.Id == phoneB1Id).IsActive.Should().BeFalse();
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
