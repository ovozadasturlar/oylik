using Avalonia.Headless.XUnit;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Oylik.Client;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Legacy;
using Oylik.Legacy.Export;
using Oylik.Server.Tests;
using Oylik.Server.V2;
using Xunit;

namespace Oylik.Desktop.Tests;

/// <summary>
/// B4: Sozlamalar → «Eski bazadan ko'chirish» — haqiqiy eski <c>oylik.db</c> (Legacy PayrollService) → <c>Oylik.LegacyExport</c> CLI
/// (json + summary) → desktop sahifasi orqali haqiqiy serverga import → xulosa bilan solishtirish; rad etish, xulosasiz, ikkinchi marta.
/// </summary>
public sealed class V2LegacyImportTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo Uz = TimeZoneInfo.CreateCustomTimeZone("UZ+5", TimeSpan.FromHours(5), "UZ+5", "UZ+5");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-v2-legacy-import-" + Guid.NewGuid().ToString("N"));
    private readonly List<TestServer> _servers = [];
    private readonly List<OylikApi> _apis = [];
    private readonly List<SettingsPageViewModel> _pages = [];
    private readonly ScriptedDialogs _dialogs = new();
    private string _json = "";

    public async Task InitializeAsync()
    {
        Strings.SetLanguage(UiLanguage.UzLatn);
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(5)));
        var paths = new AppPaths(Path.Combine(_root, "old"));
        paths.EnsureCreated();
        using (var service = new PayrollService(paths, clock))
        {
            await service.InitializeAsync(dailyBackup: false);
            var october = new MonthKey(2026, 10);
            await service.ImportAsync(ExcelImporter.Read(SamplePath(), 30), new ImportOptions(october));
            var oct = service.FindPeriod(october)!;
            var lines = oct.Lines.OrderBy(l => l.Employee!.FullName, NameComparer.Instance).ToList();
            await service.AddAdvanceAsync(oct, lines[0], new DateOnly(2026, 10, 5), 500_000, null);
            await service.AddAdvanceAsync(oct, lines[1], new DateOnly(2026, 10, 10), 9_000_000, "ortiqcha"); // R6: qarz keyingi oyga
            await service.ClosePeriodAsync(oct);
        }
        SqliteConnection.ClearAllPools();
        _json = Path.Combine(_root, "chiqish.json");
        var log = new StringWriter();
        (await LegacyExporter.RunCliAsync(LegacyExporter.CliArgs([paths.Database, _json]), clock, log)).Should().Be(0, log.ToString());
        File.Exists(LegacyExporter.SummaryPathOf(_json)).Should().BeTrue();
    }

    public async Task DisposeAsync()
    {
        foreach (var p in _pages)
            p.Dispose();
        foreach (var a in _apis)
            await a.DisposeAsync();
        foreach (var s in _servers)
            s.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string SamplePath()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "docs", "sample.xlsx")))
            dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir ?? throw new FileNotFoundException("docs/sample.xlsx"), "docs", "sample.xlsx");
    }

    /// <summary>Yangi (bo'sh) o'rnatma + admin sahifasi.</summary>
    private async Task<(SettingsPageViewModel Page, OylikApi Api)> PageAsync(Action<IServiceCollection>? services = null)
    {
        var server = new TestServer { ExtraServices = services };
        _servers.Add(server);
        var (_, installation, apiKey, password) = await server.RegisterV2Async();
        var settings = ServerSettings.Create(null, "https://oylik.example", apiKey, installation, deviceName: "admin-pc");
        var api = new OylikApi(settings, server.Clock, _ => server.CreateClient(), _ => server.Server.CreateHandler(), HttpTransportType.LongPolling);
        _apis.Add(api);
        await api.LoginAsync("admin", password);
        var vm = new SettingsPageViewModel(api, () => _dialogs, server: api.Settings, selfUserId: api.Session!.User.Id, zone: Uz);
        _pages.Add(vm);
        await vm.LoadAsync();
        return (vm, api);
    }

    private static async Task<int> PeriodCountAsync(OylikApi api) => (await api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods)).Count;

    [AvaloniaFact]
    public async Task Export_file_is_imported_and_checked_against_its_summary()
    {
        var (vm, api) = await PageAsync();
        _dialogs.OpenLegacyExport = _json;

        // «Yo'q» — hech narsa yuborilmaydi
        _dialogs.Confirm = false;
        await vm.ImportLegacyCommand.ExecuteAsync(null);
        _dialogs.Messages.Should().ContainSingle().Which.Should().Contain("chiqish.json").And.Contain("Bir martalik");
        vm.HasLegacyImportResult.Should().BeFalse();
        (await PeriodCountAsync(api)).Should().Be(0);

        // Eski desktop serverga ulanmagan (o'z Id'si) — B4 (4a): server so'raydi, ongli tasdiq bilan o'tadi
        _dialogs.Confirm = true;
        await vm.ImportLegacyCommand.ExecuteAsync(null);
        _dialogs.Messages.Should().HaveCount(3).And.HaveElementAt(2, Strings.LegacyImportOtherInstallation);
        vm.LegacyImportError.Should().BeNull();
        vm.LastLegacyImportCheck!.Matches.Should().BeTrue(string.Join("; ", vm.LastLegacyImportCheck.TableDiffs));
        vm.LegacyImportMatches.Should().BeTrue();
        vm.LegacyImportNeedsAttention.Should().BeFalse();
        vm.LegacyImportCheckText.Should().Be(Strings.LegacyImportMatches);
        vm.LastLegacyImport!.Tables.Single(t => t.Name == "Employees").Rows.Should().BeGreaterThan(50);
        vm.LegacyImportResult.Should().Contain("Oktabr 2026").And.Contain("Noyabr 2026", "yopilgan Oktabrdan keyin ochiq Noyabr (qarz ko'chgan)");

        // Server haqiqatan to'ldi; ikkinchi marta — tushunarli rad
        (await PeriodCountAsync(api)).Should().Be(2);
        await vm.ImportLegacyCommand.ExecuteAsync(null);
        vm.LegacyImportError.Should().Be(Strings.LegacyImportNotEmpty);
        (await PeriodCountAsync(api)).Should().Be(2);
    }

    [AvaloniaFact]
    public async Task Without_a_summary_file_the_result_asks_for_a_manual_check()
    {
        var (vm, _) = await PageAsync();
        var copy = Path.Combine(_root, "nusxa.json");
        File.Copy(_json, copy);
        _dialogs.OpenLegacyExport = copy;

        await vm.ImportLegacyCommand.ExecuteAsync(null);

        vm.LegacyImportError.Should().BeNull();
        vm.LastLegacyImportCheck.Should().BeNull();
        vm.LegacyImportNeedsAttention.Should().BeTrue("xulosasiz — sariq ogohlantirish");
        vm.LegacyImportCheckText.Should().Be(Strings.LegacyImportNoSummary("nusxa.summary.json"));
    }

    [AvaloniaFact]
    public async Task Broken_file_is_reported_in_the_card_without_calling_the_server()
    {
        var (vm, api) = await PageAsync();
        var broken = Path.Combine(_root, "buzuq.json");
        await File.WriteAllTextAsync(broken, "{ bu json emas");
        _dialogs.OpenLegacyExport = broken;

        await vm.ImportLegacyCommand.ExecuteAsync(null);

        vm.LegacyImportError.Should().StartWith(Strings.LegacyImportFileInvalid("").TrimEnd());
        _dialogs.Messages.Should().BeEmpty("tasdiq so'ralmaydi");
        (await PeriodCountAsync(api)).Should().Be(0);
    }

    /// <summary>B4 (4a): boshqa o'rnatma fayli — «Yo'q» desa hech narsa yozilmaydi, xato ham yo'q.</summary>
    [AvaloniaFact]
    public async Task File_from_another_installation_is_not_imported_without_confirmation()
    {
        var (vm, api) = await PageAsync();
        _dialogs.OpenLegacyExport = _json;
        _dialogs.ConfirmAnswers.Enqueue(true);  // bir martalik ko'chirish
        _dialogs.ConfirmAnswers.Enqueue(false); // boshqa o'rnatma — yo'q

        await vm.ImportLegacyCommand.ExecuteAsync(null);

        _dialogs.Messages.Last().Should().Be(Strings.LegacyImportOtherInstallation);
        vm.LegacyImportError.Should().BeNull();
        vm.HasLegacyImportResult.Should().BeFalse();
        vm.IsImportingLegacy.Should().BeFalse();
        (await PeriodCountAsync(api)).Should().Be(0);
    }

    /// <summary>B4 (4a): server bazadan qayta o'qib farq topsa (409 IMPORT_MISMATCH) — tushunarli xato, server tafsiloti bilan; hech narsa yozilmagan.</summary>
    [AvaloniaFact]
    public async Task Server_verification_failure_is_reported_and_nothing_is_saved()
    {
        var probe = new LegacyImportEndpoints.Probe
        {
            BeforeVerify = async db => await db.Advances.Where(a => a.Amount == 500_000).ExecuteDeleteAsync(),
        };
        var (vm, api) = await PageAsync(s => s.AddSingleton(probe));
        _dialogs.OpenLegacyExport = _json;

        await vm.ImportLegacyCommand.ExecuteAsync(null);

        vm.LegacyImportError.Should().StartWith(Strings.LegacyImportVerifyFailed("").TrimEnd()).And.Contain("Advances: faylda");
        vm.HasLegacyImportResult.Should().BeFalse();
        (await PeriodCountAsync(api)).Should().Be(0);
    }

    /// <summary>Solishtiruv: jadval soni va oy yig'indisidagi farq, bir tomonda yo'q oy — hammasi ko'rsatiladi.</summary>
    [Fact]
    public void Comparison_reports_table_and_month_differences()
    {
        var expected = new ImportLegacyResponse(
            [new TableCountDto("Employees", 57), new TableCountDto("Advances", 4)],
            [new PeriodSumsDto(2026, 10, 1_000, 200, 800, 20m), new PeriodSumsDto(2026, 11, 500, 0, 500, 10m)],
            []);
        LegacyImportCheck.Compare(expected, expected).Matches.Should().BeTrue();

        var actual = expected with
        {
            Tables = [new TableCountDto("Employees", 56), new TableCountDto("Advances", 4)],
            Sums = [new PeriodSumsDto(2026, 10, 1_000, 200, 800, 20m), new PeriodSumsDto(2026, 11, 500, 0, 499, 10m), new PeriodSumsDto(2026, 12, 0, 0, 0, 0m)],
        };
        var check = LegacyImportCheck.Compare(expected, actual);
        check.Matches.Should().BeFalse();
        check.TableDiffs.Should().Equal(Strings.LegacyImportTableDiff("Employees", 57, 56));
        check.PeriodDiffs.Select(p => (p.Year, p.Month)).Should().Equal((2026, 11), (2026, 12));

        // B4 (4a): yangi server bazadan tekshirgan jadvallarni qaytaradi (Expected bilan) — ko'chirilmaydiganlar (PIN) farq emas
        var summary = expected with { Tables = [.. expected.Tables, new TableCountDto("RolePins", 2)] };
        var verified = expected with { Expected = expected.Tables };
        LegacyImportCheck.Compare(summary, verified).Matches.Should().BeTrue();
        LegacyImportCheck.Compare(summary, expected).TableDiffs.Should().ContainSingle()
            .Which.Should().Be(Strings.LegacyImportTableDiff("RolePins", 2, 0), "eski server (Expected yo'q) — hamma jadval solishtiriladi");
    }
}
