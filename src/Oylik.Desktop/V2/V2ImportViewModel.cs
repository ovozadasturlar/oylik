using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Client.Excel;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.ViewModels;
using PeriodStatus = Oylik.Contracts.V2.PeriodStatus;

namespace Oylik.Desktop.V2;

/// <summary>B4 (2d): ko'rib chiqishda ism bo'yicha moslash — server qoidasi bilan bir xil (PayrollEndpoints.Import).</summary>
public enum ImportMatch
{
    New,
    Linked,
    LinkedInactive,
    /// <summary>Faylda takror yoki bazada bir nechta shu ismli (faollardan bittasi emas) — server o'tkazadi.</summary>
    Duplicate,
}

/// <summary>Ko'rib chiqish jadvalining qatori: fayl qatori + moslash holati.</summary>
public sealed record ImportPreviewRow(ImportRow Row, ImportMatch Match)
{
    public string MatchText => Match switch
    {
        ImportMatch.New => Strings.ImportMatchNew,
        ImportMatch.Linked => Strings.ImportMatchLinked,
        ImportMatch.LinkedInactive => Strings.ImportMatchLinkedInactive,
        _ => Strings.ImportMatchDuplicate,
    };
}

/// <summary>Import oyi tanlovi (ComboBox) — joriy tilda.</summary>
public sealed record ImportMonthOption(MonthKey Key)
{
    public override string ToString() => Strings.Month(Key);
}

/// <summary>
/// B2.6 / TZ 5.7: Excel fayl desktopda o'qiladi (<see cref="ExcelImporter"/>), ko'rib chiqiladi (ogohlantirishlar, «yangi / bog'lanadi»),
/// so'ng <c>POST /import</c>. Rejimlar: «faqat xodimlar» (<see cref="ImportRequest.EmployeesOnly"/>) yoki «oy sifatida». Bir xil ismli
/// xodim — server ism bo'yicha o'zi bog'laydi (alohida tanlov yo'q); ko'rib chiqishda har qatorning holati (yangi / mavjud / takror).
/// Oy importi mavjud xodim kartasini o'zgartirmaydi (B4 2d). Yopiq oy va R5 (boshqa ochiq oy) — yuborishdan oldin ham tekshiriladi.
/// </summary>
public sealed partial class V2ImportViewModel : DialogViewModel
{
    private readonly IOylikApi _api;
    private readonly Func<IDialogs?> _dialogs;
    private readonly MonthKey? _start;
    private int _daysInMonth = 30;
    /// <summary>X (0.3.5): <see cref="NameMatch.Key"/> → xodimlar (server importi bilan bir kalit).</summary>
    private Dictionary<string, List<EmployeeV2Dto>> _staff = new(StringComparer.Ordinal);
    private List<PeriodDto> _periods = [];

    /// <summary>B4 (3a): import kaliti — fayl o'qilganda; qayta urinishda o'sha (server bajarilgan importni takrorlamaydi).</summary>
    private Guid _requestId = Guid.NewGuid();

    public V2ImportViewModel(IOylikApi api, Func<IDialogs?> dialogs, MonthKey? start)
    {
        _api = api;
        _dialogs = dialogs;
        _start = start;
    }

    public ObservableCollection<ImportMonthOption> MonthOptions { get; } = [];
    public ObservableCollection<ImportPreviewRow> Rows { get; } = [];
    public ObservableCollection<string> Messages { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPreview), nameof(ImportButtonText))] private ImportPreview? _preview;
    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ImportButtonText), nameof(LinkNote))] private bool _asPeriod = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ImportButtonText))] private ImportMonthOption? _selectedMonth;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBusy;

    public bool HasPreview => Preview is not null;

    /// <summary>Bog'lanish izohi — rejimga qarab (oy importi kartani o'zgartirmaydi).</summary>
    public string LinkNote => AsPeriod ? Strings.ImportLinkNotePeriod : Strings.ImportLinkNoteEmployees;

    /// <summary>Import bo'lgan oy (oy sifatida) — Oylik ekrani shu oyni ochadi; faqat xodimlar — null.</summary>
    public MonthKey? ImportedPeriod { get; private set; }

    /// <summary>Server javobi (muvaffaqiyatli bo'lsa).</summary>
    public ImportResponse? Result { get; private set; }

    public string ImportButtonText => Preview is null
        ? Strings.Import
        : Strings.ImportButton(AsPeriod && SelectedMonth is not null ? Strings.Month(SelectedMonth.Key) : null, Preview.Rows.Count);

    /// <summary>Sozlama (Oydagi kunlar — Сумма bo'sh bo'lsa stavka), xodim ismlari (yangi/bog'lanadi) va oylar (yopiq, R5).</summary>
    public async Task LoadAsync()
    {
        try
        {
            var settings = _api.GetAsync<SettingsDto>(ApiV2.Routes.Settings);
            var employees = _api.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees + "?includeInactive=true"); // server nofaolga ham bog'laydi
            var periods = _api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods);
            await Task.WhenAll(settings, employees, periods);
            _daysInMonth = settings.Result.DaysInMonth;
            _staff = employees.Result.GroupBy(e => NameMatch.Key(e.FullName)).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            _periods = periods.Result;
            Error = null;
        }
        catch (ServerUnavailableException)
        {
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
        }
        var start = _start ?? (_periods.OrderByDescending(p => (p.Year, p.Month)).FirstOrDefault() is { } last
            ? new MonthKey(last.Year, last.Month).Next()
            : new MonthKey(DateTime.Today.Year, DateTime.Today.Month));
        MonthOptions.Clear();
        for (var k = Shift(start, -6); k <= Shift(start, 3); k = k.Next())
            MonthOptions.Add(new ImportMonthOption(k));
        SelectedMonth = MonthOptions.First(m => m.Key == start);
    }

    private static MonthKey Shift(MonthKey key, int months)
    {
        for (; months < 0; months++)
            key = key.Previous();
        for (; months > 0; months--)
            key = key.Next();
        return key;
    }

    [RelayCommand]
    private async Task ChooseFile()
    {
        if (_dialogs() is { } dialogs && await dialogs.PickOpenExcelAsync() is { } path)
            ReadFile(path);
    }

    /// <summary>Faylni o'qib ko'rib chiqishni to'ldiradi (testda to'g'ridan-to'g'ri chaqiriladi).</summary>
    public void ReadFile(string path)
    {
        Error = null;
        try
        {
            var preview = ExcelImporter.Read(path, _daysInMonth);
            Preview = preview;
            _requestId = Guid.NewGuid(); // yangi fayl — yangi import
            FileName = $"{Path.GetFileName(path)} · {preview.SheetName}";
            Rows.Clear();
            Messages.Clear();
            var inFile = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in preview.Rows)
            {
                var match = Match(row.FullName, inFile, out var count);
                Rows.Add(new ImportPreviewRow(row, match));
                if (match == ImportMatch.Duplicate)
                    Messages.Add(count > 1 ? Strings.ImportAmbiguousName(row.FullName, count) : Strings.ImportDuplicateInFile(row.FullName));
            }

            var existing = Rows.Count(r => r.Match is ImportMatch.Linked or ImportMatch.LinkedInactive);
            var duplicates = Rows.Count(r => r.Match == ImportMatch.Duplicate);
            Summary = Strings.ImportSummary(preview.Rows.Count, preview.Rows.Count - existing - duplicates, existing, duplicates, preview.SkippedEmpty);

            foreach (var e in preview.Errors)
                Messages.Add(Strings.ImportError(e));
            var warnings = preview.Warnings.ToList();
            var bothEmpty = warnings.Where(w => w.Warnings.All(i => i.Kind == ImportIssueKind.SalaryAndDailyEmpty)).ToList();
            foreach (var w in warnings.Except(bothEmpty))
                Messages.Add($"{w.FullName} — {string.Join("; ", w.Warnings.Select(Strings.ImportIssueText))}");
            if (bothEmpty.Count > 0)
                Messages.Add(Strings.ImportBothEmpty(bothEmpty.Count));
        }
        catch (Exception ex)
        {
            Preview = null;
            Rows.Clear();
            Messages.Clear();
            Summary = "";
            Error = Strings.ReadFileFailed(ex.Message);
        }
    }

    /// <summary>
    /// Server qoidasi: faylda ikkinchi marta uchragan ism — takror; bazada bir nechta shu ismli — faollardan bittasi bo'lsa o'sha,
    /// aks holda takror (noaniq, <paramref name="count"/> — nechta). <paramref name="inFile"/> — shu paytgacha uchragan ism kalitlari.
    /// Ism — <see cref="NameMatch.Key"/> bo'yicha (kirill↔lotin, apostrof, so'z tartibi; q/k, x/h farqli).
    /// </summary>
    private ImportMatch Match(string name, HashSet<string> inFile, out int count)
    {
        count = 0;
        var key = NameMatch.Key(name);
        if (!inFile.Add(key))
            return ImportMatch.Duplicate;
        if (!_staff.TryGetValue(key, out var matches))
            return ImportMatch.New;
        if (matches.Count > 1 && matches.Count(e => e.IsActive) == 1)
            matches = [matches.Single(e => e.IsActive)];
        count = matches.Count;
        return count > 1 ? ImportMatch.Duplicate : matches[0].IsActive ? ImportMatch.Linked : ImportMatch.LinkedInactive;
    }

    [RelayCommand]
    public async Task ImportAsync()
    {
        if (Preview is not { } preview || IsBusy)
            return;
        var key = AsPeriod ? SelectedMonth?.Key : null;
        if (AsPeriod && key is null)
            return;
        if (key is { } k)
        {
            var existing = _periods.FirstOrDefault(p => p.Year == k.Year && p.Month == k.Month);
            if (existing is { Status: PeriodStatus.Closed })
            {
                Error = Strings.ImportPeriodClosed(Strings.Month(k));
                return;
            }
            if (existing is null && _periods.FirstOrDefault(p => p.Status == PeriodStatus.Open) is { } open)
            {
                Error = Strings.OpenPeriodFirst(new MonthKey(open.Year, open.Month));
                return;
            }
        }

        var target = key ?? SelectedMonth?.Key ?? new MonthKey(DateTime.Today.Year, DateTime.Today.Month);
        var rows = preview.Rows.Select(r => new ImportRowDto(r.FullName, r.MonthlySalary, r.DailyRate, r.DaysWorked, r.Advance)).ToList();
        IsBusy = true;
        try
        {
            Result = await _api.PostAsync<ImportResponse>(ApiV2.Routes.Import,
                new ImportRequest(target.Year, target.Month, rows, EmployeesOnly: key is null, RequestId: _requestId));
            ImportedPeriod = key;
            Error = null;
        }
        catch (ServerUnavailableException)
        {
            Error = Strings.ImportResultUnknown; // qayta bosish — o'sha RequestId: bajarilgan bo'lsa server avvalgi natijani qaytaradi
            return;
        }
        catch (ApiException ex) when (ex.Code == ProblemCodes.IdConflict)
        {
            Error = Strings.ImportIdConflict;
            return;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex, key);
            return;
        }
        finally
        {
            IsBusy = false;
        }
        if (_dialogs() is { } dialogs)
            await dialogs.MessageAsync(Strings.ImportTitle, Strings.ImportDoneV2(Result));
        Close();
    }

    [RelayCommand]
    private void Cancel() => Close();
}
