using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;

namespace Oylik.Desktop.V2;

/// <summary>
/// B4: <c>import-legacy</c> natijasini eksport xulosasi (<c>chiqish.summary.json</c> — <c>Oylik.LegacyExport.exe</c> yozadi) bilan
/// solishtirish: jadval qator sonlari va har oyning Jami/Avans/Qoldiq/Kun yig'indilari aynan teng bo'lishi kerak.
/// </summary>
public sealed record LegacyImportCheck(IReadOnlyList<string> TableDiffs, IReadOnlyList<PeriodSumsDto> PeriodDiffs)
{
    public bool Matches => TableDiffs.Count == 0 && PeriodDiffs.Count == 0;

    public static LegacyImportCheck Compare(ImportLegacyResponse expected, ImportLegacyResponse actual)
    {
        var tableDiffs = new List<string>();
        var actualTables = actual.Tables.ToDictionary(t => t.Name, t => t.Rows, StringComparer.Ordinal);
        // B4 (4a): server bazadan tekshirgan jadvallar (Expected bor) — faqat ular; ko'chirilmaydiganlar (rol PIN'lari, telefonlar)
        // serverda sanalmaydi (ogohlantirishda aytiladi). Eski server — hamma jadval
        var names = actual.Expected is null
            ? expected.Tables.Select(t => t.Name).Union(actual.Tables.Select(t => t.Name), StringComparer.Ordinal)
            : actual.Tables.Select(t => t.Name);
        foreach (var name in names)
        {
            var e = expected.Tables.FirstOrDefault(t => t.Name == name)?.Rows ?? 0;
            var a = actualTables.GetValueOrDefault(name);
            if (e != a)
                tableDiffs.Add(Strings.LegacyImportTableDiff(name, e, a));
        }
        // Oy: eksportda bor-u serverda yo'q (yoki aksincha) yoki biror yig'indi farq qiladi — eksportdagi qiymat bilan ko'rsatiladi
        var periodDiffs = expected.Sums.Concat(actual.Sums)
            .GroupBy(s => (s.Year, s.Month))
            .Where(g => g.Count() != 2 || g.First() != g.Last())
            .Select(g => g.First())
            .OrderBy(s => s.Year).ThenBy(s => s.Month)
            .ToList();
        return new LegacyImportCheck(tableDiffs, periodDiffs);
    }
}

/// <summary>B4: «Eski bazadan ko'chirish» (faqat Admin — Sozlamalar sahifasi Admin'ga): eksport JSON → import-legacy → xulosa bilan solishtirish.</summary>
public sealed partial class SettingsPageViewModel
{
    /// <summary>Natija matni (jadvallar, oylar); null — hali import qilinmagan.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLegacyImportResult))]
    private string? _legacyImportResult;

    /// <summary>Xulosa bilan solishtiruv qatori (✓ mos / ✗ farq / xulosa yo'q).</summary>
    [ObservableProperty] private string? _legacyImportCheckText;

    /// <summary>true — xulosa bilan aynan mos (yashil); false — farq yoki xulosa topilmadi (sariq ogohlantirish).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LegacyImportNeedsAttention))]
    private bool _legacyImportMatches;

    /// <summary>Kartadagi xato (fayl o'qilmadi, server rad etdi) — sahifa tepasidagi xato ko'rinmay qolmasin.</summary>
    [ObservableProperty] private string? _legacyImportError;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportLegacyCommand))]
    private bool _isImportingLegacy;

    public bool HasLegacyImportResult => LegacyImportResult is not null;
    public bool LegacyImportNeedsAttention => HasLegacyImportResult && !LegacyImportMatches;

    /// <summary>Oxirgi import natijasi (testlar va solishtiruv uchun).</summary>
    public ImportLegacyResponse? LastLegacyImport { get; private set; }

    public LegacyImportCheck? LastLegacyImportCheck { get; private set; }

    private bool CanImportLegacy => !IsImportingLegacy;

    [RelayCommand(CanExecute = nameof(CanImportLegacy))]
    public async Task ImportLegacyAsync()
    {
        if (_dialogs() is not { } dialogs || await dialogs.PickOpenLegacyExportAsync() is not { } path)
            return;
        LegacyImportError = null;

        LegacyExportDto? export;
        ImportLegacyResponse? expected = null;
        var summaryPath = Path.ChangeExtension(path, null) + ".summary.json";
        try
        {
            await using (var stream = File.OpenRead(path))
                export = await JsonSerializer.DeserializeAsync<LegacyExportDto>(stream, Api.Json);
            if (File.Exists(summaryPath))
            {
                await using var stream = File.OpenRead(summaryPath);
                expected = await JsonSerializer.DeserializeAsync<ImportLegacyResponse>(stream, Api.Json);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            LegacyImportError = Strings.LegacyImportFileInvalid(ex.Message);
            return;
        }
        if (export?.Tables is not { Count: > 0 })
        {
            LegacyImportError = Strings.LegacyImportFileInvalid(Path.GetFileName(path));
            return;
        }

        if (!await dialogs.ConfirmAsync(Strings.ConfirmLegacyImport(Path.GetFileName(path), export.ExportedAt.ToOffset(_zone.GetUtcOffset(export.ExportedAt))),
                defaultNo: true))
            return;

        IsImportingLegacy = true;
        ImportLegacyResponse? result = null;
        try
        {
            try
            {
                result = await _api.PostAsync<ImportLegacyResponse>(ApiV2.Routes.ImportLegacy, export);
            }
            catch (ApiException ex) when (ex.Code == ProblemCodes.InstallationMismatch)
            {
                // B4 (4a): fayl boshqa o'rnatmaniki — faqat ongli tasdiq bilan (sukut «Yo'q»)
                if (!await dialogs.ConfirmAsync(Strings.LegacyImportOtherInstallation, defaultNo: true))
                    return;
                result = await _api.PostAsync<ImportLegacyResponse>($"{ApiV2.Routes.ImportLegacy}?{ApiV2.AllowInstallationMismatchQuery}=true", export);
            }
        }
        catch (ServerUnavailableException)
        {
            // qobiq «Server yo'q» qatlamini ko'rsatadi
        }
        catch (ApiException ex)
        {
            LegacyImportError = ex.Code switch
            {
                ProblemCodes.InstallationNotEmpty => Strings.LegacyImportNotEmpty,
                ProblemCodes.ImportMismatch => Strings.LegacyImportVerifyFailed(ex.Detail ?? ex.Message),
                _ => V2Errors.Text(ex),
            };
        }
        finally
        {
            IsImportingLegacy = false;
        }
        if (result is null)
            return;

        LastLegacyImport = result;
        LastLegacyImportCheck = expected is null ? null : LegacyImportCheck.Compare(expected, result);
        LegacyImportMatches = LastLegacyImportCheck?.Matches == true;
        LegacyImportCheckText = LastLegacyImportCheck switch
        {
            null => Strings.LegacyImportNoSummary(Path.GetFileName(summaryPath)),
            { Matches: true } => Strings.LegacyImportMatches,
            var c => Strings.LegacyImportMismatch(string.Join("; ", c.TableDiffs.Concat(c.PeriodDiffs.Select(p => Strings.Month(new MonthKey(p.Year, p.Month)))))),
        };
        LegacyImportResult = string.Join("\n",
            new[] { Strings.LegacyImportTables(string.Join(", ", result.Tables.Where(t => t.Rows > 0).Select(t => $"{t.Name} {t.Rows}"))) }
                .Concat(result.Sums.OrderBy(s => s.Year).ThenBy(s => s.Month)
                    .Select(s => Strings.LegacyImportPeriod(Strings.Month(new MonthKey(s.Year, s.Month)), s.Total, s.Advance, s.Remainder)))
                .Concat(result.Warnings.Count > 0 ? [Strings.LegacyImportWarnings(result.Warnings.Count)] : []));
    }
}
