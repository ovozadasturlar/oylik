using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Oylik.Contracts;
using Oylik.Core;

namespace Oylik.Core.Tests;

/// <summary>
/// 0.3.4 (E1): kompyuter identifikatori — Windows MachineGuid'dan SHA-256 (tuz bilan), 32 kichik hex; xom GUID/SID chiqmaydi. Desktop
/// (Oylik.Client) — Windows foydalanuvchisiga ham bog'langan (perUser), agent (Oylik.Data/Sync) — faqat mashina; JOIN so'roviga o'zi
/// qo'shadi — agent kodida o'zgarish kerak emas.
/// </summary>
public sealed class MachineIdentityTests
{
    private static string? RawMachineGuid()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string;
    }

    [Fact]
    public void Windows_machine_id_is_a_stable_32_hex_hash_and_not_the_raw_guid()
    {
        var id = MachineIdentity.Read(perUser: false);
        var userId = MachineIdentity.Read(perUser: true);
        if (!OperatingSystem.IsWindows())
        {
            (id, userId).Should().Be((null, null), "Windows emas");
            return;
        }
        id.Should().NotBeNull().And.MatchRegex("^[0-9a-f]{32}$");
        userId.Should().NotBeNull().And.MatchRegex("^[0-9a-f]{32}$");
        (MachineIdentity.Read(false), MachineIdentity.Read(true)).Should().Be((id, userId), "barqaror");
        (id == userId).Should().BeFalse("desktop (Windows foydalanuvchisi bilan) va agent (faqat mashina) identifikatori farqli");
        var raw = RawMachineGuid()!;
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User!.Value;
        // Xom qiymat chiqmasin — tekshiruv xabarida ham ko'rinmasin (bool bilan)
        var hex = raw.Replace("-", "").ToLowerInvariant();
        foreach (var value in new[] { id!, userId! })
            (value.Contains(hex[..8], StringComparison.OrdinalIgnoreCase) || string.Equals(value, raw, StringComparison.OrdinalIgnoreCase)
             || value.Contains(sid, StringComparison.OrdinalIgnoreCase))
                .Should().BeFalse("xom MachineGuid/SID emas — xesh");
        (MachineIdentity.FromMachineGuid(raw) == id).Should().BeTrue("MachineGuid'dan hisoblanadi");
        (MachineIdentity.FromMachineGuid(raw, sid) == userId).Should().BeTrue("MachineGuid + joriy foydalanuvchi SID'idan hisoblanadi");
    }

    [Fact]
    public void Hash_ignores_case_and_surrounding_spaces_and_blank_gives_null()
    {
        const string guid = "0f8fad5b-d9cb-469f-a165-70867728950e";
        var id = MachineIdentity.FromMachineGuid(guid);
        id.Should().MatchRegex("^[0-9a-f]{32}$");
        MachineIdentity.FromMachineGuid("  " + guid.ToUpperInvariant() + " ").Should().Be(id);
        MachineIdentity.FromMachineGuid("1f8fad5b-d9cb-469f-a165-70867728950e").Should().NotBe(id);
        MachineIdentity.FromMachineGuid(null).Should().BeNull();
        MachineIdentity.FromMachineGuid("  ").Should().BeNull();
    }

    /// <summary>Bitta PC (bir GUID) — ikki Windows hisobi: ikki desktop identifikatori; mashina identifikatori (agent) ulardan farqli.</summary>
    [Fact]
    public void Per_user_hash_differs_by_account_and_from_the_machine_hash()
    {
        const string guid = "0f8fad5b-d9cb-469f-a165-70867728950e";
        const string sidA = "S-1-5-21-1004336348-1177238915-682003330-1001";
        const string sidB = "S-1-5-21-1004336348-1177238915-682003330-1002";
        var machine = MachineIdentity.FromMachineGuid(guid);
        var a = MachineIdentity.FromMachineGuid(guid, sidA);
        var b = MachineIdentity.FromMachineGuid(guid, sidB);
        new[] { machine, a, b }.Should().OnlyHaveUniqueItems().And.AllSatisfy(x => x.Should().MatchRegex("^[0-9a-f]{32}$"));
        MachineIdentity.FromMachineGuid(" " + guid.ToUpperInvariant(), " " + sidA.ToLowerInvariant() + " ").Should().Be(a, "barqaror");
        MachineIdentity.FromMachineGuid("1f8fad5b-d9cb-469f-a165-70867728950e", sidA).Should().NotBe(a, "boshqa PC");
        MachineIdentity.FromMachineGuid(guid, " ").Should().BeNull("SID bo'sh — mashina identifikatoriga tushmaydi");
        MachineIdentity.FromMachineGuid(null, sidA).Should().BeNull();
    }

    /// <summary>JOIN tanasini ushlab, soxta javob qaytaradi.</summary>
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public JoinInstallationRequest? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = JsonSerializer.Deserialize<JoinInstallationRequest>(await request.Content!.ReadAsStringAsync(ct), Api.Json);
            var body = JsonSerializer.Serialize(new JoinInstallationResponse(Request!.InstallationId, "kalit", 0), Api.Json);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>
    /// Agent (Oylik.Data/Sync) — mashina identifikatori (Windows foydalanuvchisiz; bitta kompyuter — bitta agent), haqiqiy qiymat bilan
    /// (agent kodida o'zgarish yo'q). Desktop klienti — Client.Tests'da.
    /// </summary>
    [Fact]
    public async Task Agent_client_sends_the_machine_id_on_join()
    {
        var agent = new CaptureHandler();
        await new Oylik.Data.Sync.ServerClient("http://127.0.0.1:5000", null, new HttpClient(agent))
            .JoinAsync(Guid.NewGuid(), "123456", "Sinov-PC (agent)", ClientKind.Agent);

        agent.Request!.Should().Match<JoinInstallationRequest>(r => r.MachineId == MachineIdentity.Get(false) && r.Kind == ClientKind.Agent);
        if (OperatingSystem.IsWindows())
            (agent.Request!.MachineId is not null && agent.Request.MachineId != MachineIdentity.Get(perUser: true))
                .Should().BeTrue("agent — foydalanuvchisiz mashina identifikatori");

        using (MachineIdentity.Use(perUser => perUser ? new string('b', 32) : new string('a', 32)))
            await new Oylik.Data.Sync.ServerClient("http://127.0.0.1:5000", null, new HttpClient(agent))
                .JoinAsync(Guid.NewGuid(), "123456", "Sinov-PC (agent)", ClientKind.Agent);
        agent.Request!.MachineId.Should().Be(new string('a', 32));
    }
}
