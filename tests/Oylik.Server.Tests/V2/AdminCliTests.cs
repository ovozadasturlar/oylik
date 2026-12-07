using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Xunit;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B4 (1g): tiklash faqat server operatoridan — <c>admin list | reset-password | join-code</c> (ishlab turgan server bazasida),
/// audit yozuvi bilan; parol va kod faqat konsolga.
/// </summary>
public sealed class AdminCliTests : IDisposable
{
    private readonly TestServer _server = new();

    public void Dispose() => _server.Dispose();

    private async Task<(int Code, string Output)> CliAsync(params string[] args)
    {
        using var scope = _server.Services.CreateScope();
        var output = new StringWriter();
        var code = await AdminCli.RunAsync(["admin", .. args], scope.ServiceProvider.GetRequiredService<ServerDb>(), _server.Clock, output);
        return (code, output.ToString());
    }

    private async Task<List<AuditRecord>> AuditAsync(Guid installation)
    {
        using var scope = _server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ServerDb>().AuditLog.AsNoTracking()
            .Where(a => a.InstallationId == installation && a.Machine == AdminCli.Machine).ToListAsync();
    }

    private Task<HttpResponseMessage> LoginAsync(string apiKey, string password)
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(Api.ApiKeyHeader, apiKey);
        return client.PostAsJsonAsync(ApiV2.Routes.Login, new LoginRequest("admin", password, "Test-PC"), Api.Json);
    }

    [Fact]
    public async Task List_shows_installations_with_counts_and_key_kinds()
    {
        var (desktop, id, _, _) = await _server.RegisterV2Async("Sinov korxona");
        await TestServer.PutEmployeesAsync(desktop, new EmployeeDto(Guid.NewGuid(), "Sinov Xodim", null, true, _server.Clock.GetUtcNow(), TabelNo: "1"));

        var (code, output) = await CliAsync("list");

        code.Should().Be(AdminCli.Ok);
        output.Should().Contain(id.ToString()).And.Contain("«Sinov korxona»").And.Contain("kalitlar: desktop 1, agent 0").And.Contain("hisob 1");
        output.Should().NotContain("Sinov Xodim", "xodim ismlari konsolga chiqmaydi");
    }

    /// <summary>
    /// R1: 0.2.0 dan yangilangan bazada xodimlar faqat v1 jadvalida (Staff bo'sh) — list v1 sonini ham ko'rsatadi (yo'riqnoma §0.1
    /// «0 xodim → to'xtash» qoidasi shu songa tayanadi); v2 xodim ikkalasida (v1 nusxa) sanaladi. Ism chiqmaydi.
    /// </summary>
    [Fact]
    public async Task List_counts_v1_employees_of_an_upgraded_database_next_to_v2_staff()
    {
        var (_, legacy, _, _) = await _server.RegisterV2Async("Eski korxona");
        using (var scope = _server.Services.CreateScope()) // 0.2.0 bazasi: faqat v1 jadvali (import-legacy'gacha)
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            foreach (var (name, active) in new[] { ("Sinov Bir", true), ("Sinov Ikki", false) })
                db.Employees.Add(new EmployeeSnapshot
                {
                    InstallationId = legacy, EmployeeId = Guid.NewGuid(), FullName = name, IsActive = active, UpdatedAt = _server.Clock.GetUtcNow(),
                });
            await db.SaveChangesAsync();
        }
        var (_, current, apiKey, password) = await _server.RegisterV2Async("Yangi korxona");
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        (await admin.PostAsJsonAsync(ApiV2.Routes.Employees, new CreateEmployeeRequest("Sinov Uch"), Api.Json)).EnsureSuccessStatusCode();

        var (code, output) = await CliAsync("list");

        code.Should().Be(AdminCli.Ok);
        var lines = output.Split(Environment.NewLine, StringSplitOptions.TrimEntries);
        lines[Array.FindIndex(lines, l => l.StartsWith(legacy.ToString(), StringComparison.Ordinal)) + 1]
            .Should().StartWith("xodim 0 (v1 2) ·", "v1 xodimlar (nofaol ham) — import-legacy'gacha Staff bo'sh");
        lines[Array.FindIndex(lines, l => l.StartsWith(current.ToString(), StringComparison.Ordinal)) + 1]
            .Should().StartWith("xodim 1 (v1 1) ·");
        output.Should().NotContain("Sinov Bir").And.NotContain("Sinov Uch");
    }

    [Fact]
    public async Task Reset_password_gives_a_new_admin_password_closes_admin_sessions_and_is_audited()
    {
        var (_, id, apiKey, password) = await _server.RegisterV2Async();
        var (session, _) = await _server.LoginV2Async(apiKey, "admin", password);

        var (code, output) = await CliAsync("reset-password", "--installation", id.ToString());

        code.Should().Be(AdminCli.Ok, output);
        var newPassword = Regex.Match(output, "Parol: (\\S+)").Groups[1].Value;
        newPassword.Should().NotBeEmpty().And.NotBe(password);
        (await LoginAsync(apiKey, password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "eski parol");
        (await LoginAsync(apiKey, newPassword)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await session.GetAsync(ApiV2.Routes.Users)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "admin sessiyalari yopildi");
        var audit = (await AuditAsync(id)).Should().ContainSingle().Subject;
        audit.Should().Match<AuditRecord>(a => a.Entity == "User" && a.Field == "Password");
        (audit.NewValue ?? "").Should().NotContain(newPassword, "parol bazaga yozilmaydi");
    }

    [Fact]
    public async Task Reset_password_creates_the_admin_when_the_installation_has_none()
    {
        var (_, id, apiKey, _) = await _server.RegisterV2Async();
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
            db.Users.RemoveRange(db.Users.Where(u => u.InstallationId == id));
            await db.SaveChangesAsync();
        }

        var (code, output) = await CliAsync("reset-password", "--installation", id.ToString());

        code.Should().Be(AdminCli.Ok, output);
        output.Should().Contain("Admin hisobi yaratildi.");
        (await LoginAsync(apiKey, Regex.Match(output, "Parol: (\\S+)").Groups[1].Value)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AuditAsync(id)).Should().ContainSingle(a => a.Field == "Created");
    }

    [Fact]
    public async Task Join_code_has_the_requested_kind_and_is_single_use()
    {
        var (_, id, _, _) = await _server.RegisterV2Async();

        var (code, output) = await CliAsync("join-code", "--installation", id.ToString(), "--kind", "desktop");

        code.Should().Be(AdminCli.Ok, output);
        output.Should().Contain($"Kompyuter ID: {id}");
        var joinCode = Regex.Match(output, "uchun\\): ([0-9]{6})").Groups[1].Value;
        var asAgent = await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(id, joinCode, "Agent", ClientKind.Agent), Api.Json);
        asAgent.StatusCode.Should().Be(HttpStatusCode.BadRequest, "kompyuter kodi");
        (await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(id, joinCode, "Yangi kompyuter"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation, new JoinInstallationRequest(id, joinCode, "Yana"), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "bir martalik");
        (await AuditAsync(id)).Should().ContainSingle(a => a.Entity == "JoinCode" && a.NewValue == "Desktop");

        var (agentExit, agentOutput) = await CliAsync("join-code", "--installation", id.ToString(), "--kind", "agent");
        agentExit.Should().Be(AdminCli.Ok);
        (await _server.CreateClient().PostAsJsonAsync(Api.Routes.JoinInstallation,
            new JoinInstallationRequest(id, Regex.Match(agentOutput, "uchun\\): ([0-9]{6})").Groups[1].Value, "Agent", ClientKind.Agent), Api.Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("")]
    [InlineData("nomalum")]
    [InlineData("reset-password")]
    [InlineData("reset-password --installation bu-guid-emas")]
    [InlineData("reset-password --installation 00000000-0000-0000-0000-000000000001")]
    [InlineData("join-code --installation 00000000-0000-0000-0000-000000000001 --kind telefon")]
    public async Task Wrong_usage_changes_nothing(string args)
    {
        var (code, output) = await CliAsync(args.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        code.Should().Be(AdminCli.Usage);
        output.Should().Contain("Foydalanish:");
    }
}
