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

/// <summary>Import oyi tanlovi (ComboBox) — joriy tilda.</summary>
public sealed record ImportMonthOption(MonthKey Key)
{
    public override string ToString() => Strings.Month(Key);
}

/// <summary>
/// B2.6 / TZ 5.7: Excel fayl desktopda o'qiladi (<see cref="ExcelImporter"/>), ko'rib chiqiladi (ogohlantirishlar, «yangi / bog'lanadi»),
/// so'ng <c>POST /import</c>. Rejimlar: «faqat xodimlar» (<see cref="ImportRequest.EmployeesOnly"/>) yoki «oy sifatida». Bir xil ismli
/// xodim — server ism bo'yicha o'zi bog'laydi (alohida tanlov yo'q). Yopiq oy va R5 (boshqa ochiq oy) — yuborishdan oldin ham tekshiriladi.
/// </summary>
public sealed partial class V2ImportViewModel : DialogViewModel
{
    private readonly IOylikApi _api;
    private readonly Func<IDialogs?> _dialogs;
    private readonly MonthKey? _start;
    private int _daysInMonth = 30;
    private HashSet<string> _names = new(NameComparer.Instance);
    private List<PeriodDto> _periods = [];

    public V2ImportViewModel(IOylikApi api, Func<IDialogs?> dialogs, MonthKey? start)
    {
        _api = api;
        _dialogs = dialogs;
        _start = start;
    }

    public ObservableCollection<ImportMonthOption> MonthOptions { get; } = [];
    public ObservableCollection<ImportRow> Rows { get; } = [];
    public ObservableCollection<string> Messages { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPreview), nameof(ImportButtonText))] private ImportPreview? _preview;
    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ImportButtonText))] private bool _asPeriod = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ImportButtonText))] private ImportMonthOption? _selectedMonth;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBusy;

    public bool HasPreview => Preview is not null;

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
            var employees = _api.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees);
            var periods = _api.GetAsync<List<PeriodDto>>(ApiV2.Routes.Periods);
            await Task.WhenAll(settings, employees, periods);
            _daysInMonth = settings.Result.DaysInMonth;
            _names = employees.Result.Select(e => e.FullName).ToHashSet(NameComparer.Instance);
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
            FileName = $"{Path.GetFileName(path)} · {preview.SheetName}";
            Rows.Clear();
            foreach (var row in preview.Rows)
                Rows.Add(row);

            var existing = preview.Rows.Count(r => _names.Contains(r.FullName));
            Summary = Strings.ImportSummary(preview.Rows.Count, preview.Rows.Count - existing, existing, preview.SkippedEmpty);

            Messages.Clear();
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
            Result = await _api.PostAsync<ImportResponse>(ApiV2.Routes.Import, new ImportRequest(target.Year, target.Month, rows, EmployeesOnly: key is null));
            ImportedPeriod = key;
            Error = null;
        }
        catch (ServerUnavailableException)
        {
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
