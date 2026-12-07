using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Server.V2;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;
using UserRole = Oylik.Contracts.V2.UserRole;
using Oylik.Legacy;
using Oylik.Legacy.Export;

namespace Oylik.Server.Tests.V2;

/// <summary>
/// B1.6 (docs/api-v2.md §7): desktop bazasi (docs/sample.xlsx dan, 3 oy, R6/R8 qarz zanjiri) → <c>--export-legacy</c> →
/// <c>import-legacy</c>: jadval sonlari va oy yig'indilari eksport xulosasi bilan teng, har oy sahifasi eski PayrollService bilan bir xil,
/// voqealar Id bo'yicha birlashadi, ikkinchi import — 409, sirlar eksportda yo'q.
/// </summary>
public abstract class LegacyImportScenarios : IAsyncLifetime
{
    private TestServer _server = null!;
    private readonly List<TestServer> _extra = [];

    /// <summary>null — o'tkazib yuboriladi (PG berilmagan).</summary>
    protected abstract TestServer? CreateServer(Action<IServiceCollection>? services = null);

    protected virtual Task CleanupAsync() => Task.CompletedTask;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-legacy-" + Guid.NewGuid().ToString("N"));
    private AppPaths Paths => new(_root);

    public Task InitializeAsync()
    {
        Paths.EnsureCreated();
        _server = CreateServer()!;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _server?.Dispose();
        foreach (var s in _extra)
            s.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        await CleanupAsync();
    }

    private static string SamplePath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "docs", "sample.xlsx")))
            dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir ?? throw new FileNotFoundException("docs/sample.xlsx"), "docs", "sample.xlsx");
    }

    /// <summary>Okt (import, avanslar, ortiqcha avans → qarz), Noy (qarz ko'chgan), Dek (ochiq). Qaytaradi: desktopdagi qo'lda voqea.</summary>
    private async Task<(PayrollService Service, Core.Domain.AttendanceEvent Manual)> DesktopAsync()
    {
        var service = new PayrollService(Paths, _server.Clock);
        await service.InitializeAsync(dailyBackup: false);
        await service.SaveSettingsAsync(s =>
        {
            s.CompanyName = "Sinov korxona";
            s.AbsentAfterMinutes = 45;
        });
        var october = new MonthKey(2026, 10);
        await service.ImportAsync(ExcelImporter.Read(SamplePath(), 30), new ImportOptions(october));
        var oct = service.FindPeriod(october)!;
        var lines = oct.Lines.OrderBy(l => l.Employee!.FullName, NameComparer.Instance).ToList();
        await service.SetDaysWorkedAsync(oct, lines[0], 26);
        await service.AddAdvanceAsync(oct, lines[0], new DateOnly(2026, 10, 5), 500_000, null);
        await service.SetDaysWorkedAsync(oct, lines[1], 3);
        await service.AddAdvanceAsync(oct, lines[1], new DateOnly(2026, 10, 10), 5_000_000, "ortiqcha"); // R6: qarz keyingi oyga
        var manual = await service.AddManualEventAsync(lines[0].Employee!, AttendanceEventType.In, new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.FromHours(5)), "eshik");
        await service.AddManualEventAsync(lines[2].Employee!, AttendanceEventType.In, new DateTimeOffset(2026, 10, 12, 8, 5, 0, TimeSpan.FromHours(5)), null);
        await service.ClosePeriodAsync(oct);

        var nov = service.FindPeriod(october.Next())!;
        await service.SetDaysWorkedAsync(nov, nov.Lines.First(l => l.EmployeeId == lines[1].EmployeeId), 20);
        await service.AddAdvanceAsync(nov, nov.Lines.First(l => l.EmployeeId == lines[0].EmployeeId), new DateOnly(2026, 11, 3), 700_000, null);
        await service.ClosePeriodAsync(nov);
        var dec = service.FindPeriod(october.Next().Next())!;
        await service.SetDaysWorkedAsync(dec, dec.Lines.First(l => l.EmployeeId == lines[2].EmployeeId), 7.5m);
        return (service, manual);
    }

    protected async Task Export_then_import_reproduces_three_months_exactly()
    {
        var (service, manual) = await DesktopAsync();
        using var _ = service;

        var (desktop, installation, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        // O'tish davri: eski desktop shu xodimni (eski nomi bilan) va qo'lda voqeani serverga allaqachon yuborgan
        await TestServer.PutEmployeesAsync(desktop, new EmployeeDto(manual.EmployeeId, "eski nom", null, true, DateTimeOffset.UtcNow, TabelNo: "1"));
        (await desktop.PostAsJsonAsync(Api.Routes.Events, new List<AttendanceEventDto>
            { new(manual.Id, manual.EmployeeId, AttendanceType.In, manual.OccurredAt, null) }, Api.Json)).EnsureSuccessStatusCode();

        var export = await LegacyExporter.ExportAsync(Paths.Database, _server.Clock);
        export.Export.Tables.Keys.Should().BeEquivalentTo(LegacyExporter.TableNames);
        var json = System.Text.Json.JsonSerializer.Serialize(export.Export, Api.Json);
        json.Should().NotContain("\"apiKey\":\"").And.NotContain("\"hash\"").And.NotContain("\"salt\"");
        export.Summary.Sums.Should().HaveCount(3);

        var res = await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export.Export, Api.Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var imported = (await res.Content.ReadFromJsonAsync<ImportLegacyResponse>(Api.Json))!;
        imported.Sums.Should().Equal(export.Summary.Sums);
        imported.Tables.Should().BeEquivalentTo(export.Summary.Tables);
        imported.Warnings.Should().Contain(w => w.StartsWith("1 voqea serverda bor edi"));

        // Har oy sahifasi eski PayrollService bilan bir xil
        var periods = (await admin.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!;
        periods.Select(p => (p.Month, p.Status)).Should().BeEquivalentTo([(10, PeriodStatus.Closed), (11, PeriodStatus.Closed), (12, PeriodStatus.Open)]);
        foreach (var p in periods)
        {
            var page = (await admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(p.Id), Api.Json))!;
            var local = service.FindPeriod(new MonthKey(p.Year, p.Month))!;
            page.Period.Id.Should().Be(local.Id, "Id'lar saqlanadi");
            page.Lines.Select(l => (l.EmployeeId, l.DaysWorked, l.Total, l.AdvanceTotal, l.Remainder))
                .Should().BeEquivalentTo(local.Lines.Select(l => (l.EmployeeId, l.DaysWorked, l.Total, l.AdvanceTotal, l.Remainder)), $"{p.Month}-oy");
            var s = PeriodSummary.Of(local.Lines);
            page.Summary.Should().Match<PayrollSummaryDto>(x => x.TotalSalary == s.Total && x.TotalAdvance == s.AdvanceTotal && x.TotalRemainder == s.Remainder);
            p.Summary.Should().Match<PayrollSummaryDto>(x => x.Employees == s.EmployeeCount && x.TotalSalary == s.Total && x.TotalAdvance == s.AdvanceTotal
                                                              && x.TotalRemainder == s.Remainder, $"{p.Month}-oy: ro'yxatdagi xulosa (TZ 5.5)");
            page.Period.Summary.Should().BeNull("xulosa faqat ro'yxatda");
        }
        var nov = (await admin.GetFromJsonAsync<PayrollPageDto>(ApiV2.Routes.Period(periods.Single(p => p.Month == 11).Id), Api.Json))!;
        nov.Lines.Should().Contain(l => l.DebtCarried > 0, "R6 qarzi ko'chgan");

        // Xodim Id bo'yicha eski qiymatlar bilan; v1 nusxa (telefon) ham; voqealar birlashdi; sozlama ko'chdi
        var staff = (await admin.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!;
        staff.Should().HaveCount(57);
        var olim = staff.Single(e => e.Id == manual.EmployeeId);
        olim.FullName.Should().NotBe("eski nom");
        var (phone, _) = await _server.PairAsync(desktop, installation);
        (await phone.GetFromJsonAsync<List<EmployeeDto>>(Api.Routes.Employees, Api.Json))!.Should().Contain(e => e.Id == olim.Id && e.FullName == olim.FullName);
        (await phone.GetFromJsonAsync<EventsPageResponse>($"{Api.Routes.Events}?sinceSeq=0", Api.Json))!.Events.Should().HaveCount(2);
        var legacySettings = (await admin.GetFromJsonAsync<SettingsDto>(ApiV2.Routes.Settings, Api.Json))!;
        (legacySettings.CompanyName, legacySettings.Policy.AbsentAfterMinutes).Should().Be(("Sinov korxona", 45), "H12 «Kelmadi» chegarasi ham ko'chadi");
        var audit = (await admin.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?limit=500", Api.Json))!;
        audit.Items.Should().Contain(a => a.UserLogin == LegacyImportEndpoints.ImportLogin).And.Contain(a => a.Action == "Installation.ImportLegacy");

        // Ikkinchi import — bo'sh emas
        var again = await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export.Export, Api.Json);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await again.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Code.Should().Be(ProblemCodes.InstallationNotEmpty);
    }

    protected async Task Import_is_admin_only_and_all_or_nothing()
    {
        var (service, _) = await DesktopAsync();
        using var __ = service;
        var (_, _, apiKey, password) = await _server.RegisterV2Async();
        var (admin, _) = await _server.LoginV2Async(apiKey, "admin", password);
        (await admin.PostAsJsonAsync(ApiV2.Routes.Users, new CreateUserRequest("bux", "Bux", UserRole.Buxgalter, "parol-123"), Api.Json)).EnsureSuccessStatusCode();
        var (bux, _) = await _server.LoginV2Async(apiKey, "bux", "parol-123");
        var export = (await LegacyExporter.ExportAsync(Paths.Database, _server.Clock)).Export;

        (await bux.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export, Api.Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Buzilgan eksport (avans yo'q qatorga) — 400, hech narsa yozilmaydi (tranzaksiya)
        var tables = export.Tables.ToDictionary();
        var advances = System.Text.Json.Nodes.JsonNode.Parse(tables["Advances"].GetRawText())!.AsArray();
        advances[0]!["payrollLineId"] = Guid.NewGuid().ToString();
        tables["Advances"] = System.Text.Json.JsonSerializer.SerializeToElement(advances);
        var broken = await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export with { Tables = tables }, Api.Json);
        broken.StatusCode.Should().Be(HttpStatusCode.BadRequest, await broken.Content.ReadAsStringAsync());
        (await admin.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Should().BeEmpty();
        (await admin.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees, Api.Json))!.Should().BeEmpty();

        // B4 (2e): chegaradan katta summa (qator stavkasi > MaxMoney) — 400, hech narsa yozilmaydi
        tables = export.Tables.ToDictionary();
        var lines = System.Text.Json.Nodes.JsonNode.Parse(tables["Lines"].GetRawText())!.AsArray();
        lines[0]!["dailyRate"] = ApiV2.MaxMoney + 1;
        tables["Lines"] = System.Text.Json.JsonSerializer.SerializeToElement(lines);
        var huge = await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export with { Tables = tables }, Api.Json);
        huge.StatusCode.Should().Be(HttpStatusCode.BadRequest, await huge.Content.ReadAsStringAsync());
        (await huge.Content.ReadFromJsonAsync<ProblemDto>(Api.Json))!.Title.Should().Contain("Lines").And.Contain("chegaradan");
        (await admin.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Should().BeEmpty();

        // To'g'risi keyin o'tadi
        (await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export, Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    protected async Task Cli_writes_export_and_summary_files()
    {
        var (service, _) = await DesktopAsync();
        service.Dispose();
        SqliteConnection.ClearAllPools();
        var output = Path.Combine(_root, "chiqish.json");
        var log = new StringWriter();
        (await LegacyExporter.RunCliAsync(["--export-legacy", Paths.Database, output], _server.Clock, log)).Should().Be(0, log.ToString());
        var export = System.Text.Json.JsonSerializer.Deserialize<LegacyExportDto>(await File.ReadAllTextAsync(output), Api.Json)!;
        export.SourcePath.Should().Be("oylik.db");
        var summary = System.Text.Json.JsonSerializer.Deserialize<ImportLegacyResponse>(await File.ReadAllTextAsync(LegacyExporter.SummaryPathOf(output)), Api.Json)!;
        summary.Tables.Single(t => t.Name == "Employees").Rows.Should().Be(57);
        (await LegacyExporter.RunCliAsync(["--export-legacy", Path.Combine(_root, "yoq.db"), output], _server.Clock, log)).Should().Be(1);

        // B2.8a: tools/Oylik.LegacyExport — «<db> <json>» (va eski «--export-legacy <db> <json>») bir xil natija beradi
        var toolOutput = Path.Combine(_root, "yangi-papka", "vosita.json");
        (await LegacyExporter.RunCliAsync(LegacyExporter.CliArgs([Paths.Database, toolOutput]), _server.Clock, log)).Should().Be(0, log.ToString());
        (await File.ReadAllTextAsync(LegacyExporter.SummaryPathOf(toolOutput))).Should().Be(await File.ReadAllTextAsync(LegacyExporter.SummaryPathOf(output)));
        LegacyExporter.CliArgs(["--export-legacy", "a", "b"]).Should().Equal("--export-legacy", "a", "b");
        var usage = new StringWriter();
        (await LegacyExporter.RunCliAsync(LegacyExporter.CliArgs([]), _server.Clock, usage)).Should().Be(2);
        usage.ToString().Should().Contain("Oylik.LegacyExport.exe");
    }

    /// <summary>Tranzaksiya: birinchi saqlash (oylar, xodimlar, voqealar) o'tgandan keyin oxirgi saqlashda xato — hech narsa qolmaydi.</summary>
    protected async Task Failure_at_the_final_save_rolls_everything_back()
    {
        var probe = new LegacyImportEndpoints.Probe { BeforeFinalSave = () => throw new InvalidOperationException("sinov: oxirgi saqlashda xato") };
        var server = CreateServer(s => s.AddSingleton(probe))!;
        _extra.Add(server);
        var (service, _) = await DesktopAsync();
        using var __ = service;
        var (_, _, apiKey, password) = await server.RegisterV2Async();
        var (admin, _) = await server.LoginV2Async(apiKey, "admin", password);
        var export = (await LegacyExporter.ExportAsync(Paths.Database, server.Clock)).Export;

        (await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export, Api.Json)).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await admin.GetFromJsonAsync<List<PeriodDto>>(ApiV2.Routes.Periods, Api.Json))!.Should().BeEmpty();
        (await admin.GetFromJsonAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true", Api.Json))!.Should().BeEmpty();
        var audit = (await admin.GetFromJsonAsync<AuditPageDto>($"{ApiV2.Routes.Audit}?limit=500", Api.Json))!;
        audit.Items.Should().NotContain(a => a.UserLogin == LegacyImportEndpoints.ImportLogin);

        probe.BeforeFinalSave = null; // xato yo'qolsa — to'liq o'tadi (yarim yozuv to'sqinlik qilmaydi)
        (await admin.PostAsJsonAsync(ApiV2.Routes.ImportLegacy, export, Api.Json)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}

public sealed class LegacyImportTests : LegacyImportScenarios
{
    protected override TestServer CreateServer(Action<IServiceCollection>? services = null) => new() { ExtraServices = services };

    [Fact]
    public Task Export_then_import_reproduces_three_months_exactly_() => Export_then_import_reproduces_three_months_exactly();

    [Fact]
    public Task Import_is_admin_only_and_all_or_nothing_() => Import_is_admin_only_and_all_or_nothing();

    [Fact]
    public Task Cli_writes_export_and_summary_files_() => Cli_writes_export_and_summary_files();

    [Fact]
    public Task Failure_at_the_final_save_rolls_everything_back_() => Failure_at_the_final_save_rolls_everything_back();
}

/// <summary>Xuddi shu ssenariylar haqiqiy PostgreSQL'da (timestamptz, kompozit FK, tranzaksiya) — faqat <c>OYLIK_TEST_PG</c> bilan.</summary>
public sealed class LegacyImportPostgresTests : LegacyImportScenarios
{
    private readonly List<string> _databases = [];

    private static string? Admin => Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);

    protected override TestServer? CreateServer(Action<IServiceCollection>? services = null)
    {
        if (string.IsNullOrWhiteSpace(Admin))
            return null;
        var database = "oylik_test_" + Guid.NewGuid().ToString("N");
        _databases.Add(database);
        return new TestServer(new Npgsql.NpgsqlConnectionStringBuilder(Admin) { Database = database }.ConnectionString) { ExtraServices = services };
    }

    protected override async Task CleanupAsync()
    {
        if (_databases.Count == 0)
            return;
        Npgsql.NpgsqlConnection.ClearAllPools();
        await using var conn = new Npgsql.NpgsqlConnection(Admin);
        await conn.OpenAsync();
        foreach (var database in _databases)
        {
            await using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public Task Export_then_import_reproduces_three_months_exactly_() => Export_then_import_reproduces_three_months_exactly();

    [PostgresFact]
    public Task Import_is_admin_only_and_all_or_nothing_() => Import_is_admin_only_and_all_or_nothing();

    [PostgresFact]
    public Task Failure_at_the_final_save_rolls_everything_back_() => Failure_at_the_final_save_rolls_everything_back();
}
