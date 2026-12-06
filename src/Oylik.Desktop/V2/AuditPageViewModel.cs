using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;

namespace Oylik.Desktop.V2;

/// <summary>Audit xodim filtri: null — barcha xodimlar.</summary>
public sealed record AuditEmployeeOption(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Audit qatori (TZ 5.9): qachon · kim · qayerdan · xodim · nima · eski → yangi · izoh.</summary>
public sealed class AuditRowV2(AuditEntryDto dto, string? employee, TimeZoneInfo zone)
{
    public AuditEntryDto Dto { get; } = dto;
    public string At { get; } = TimeZoneInfo.ConvertTime(dto.At, zone).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
    public string Who => Dto.UserLogin ?? "—";
    public string Where => Dto.Machine ?? "";
    public string Employee { get; } = employee ?? "";
    public string What => Strings.AuditActionV2(Dto.Action);
    public string Change => Dto.OldValue is null && Dto.NewValue is null ? "" : $"{Dto.OldValue ?? "—"} → {Dto.NewValue ?? "—"}";
    public string Comment => Dto.Target ?? "";

    /// <summary>Qator ToolTip'i — kesilgan ustunlarning to'liq matni.</summary>
    public string Details => string.Join(Environment.NewLine, new[] { What, Change, Comment }.Where(t => t.Length > 0));
}

/// <summary>
/// B2.7 Audit ekrani (TZ 5.9): <c>GET /audit</c> — yangidan eskiga, kursor bilan sahifalash («Yana yuklash»), sana oralig'i va xodim filtri.
/// Admin/Buxgalter (server Writers). Turtki kelganda — faqat birinchi sahifa ko'rinib turgan bo'lsa yangilanadi (o'qilayotgan ro'yxat sakramaydi).
/// </summary>
public sealed partial class AuditPageViewModel : ObservableObject
{
    private readonly IOylikApi _api;
    private readonly TimeZoneInfo _zone;
    private readonly int _pageSize;
    private Dictionary<Guid, string> _names = [];
    private string? _next;
    private bool _loadedMore;
    private bool _quiet;
    private int _version;

    public AuditPageViewModel(IOylikApi api, TimeZoneInfo? zone = null, int pageSize = 100)
    {
        _api = api;
        _zone = zone ?? TimeZoneInfo.Local;
        _pageSize = pageSize;
        EmployeeOptions.Add(new AuditEmployeeOption(null, Strings.AllEmployees));
        _employee = EmployeeOptions[0];
    }

    public ObservableCollection<AuditRowV2> Items { get; } = [];
    public ObservableCollection<AuditEmployeeOption> EmployeeOptions { get; } = [];

    [ObservableProperty] private AuditEmployeeOption? _employee;

    /// <summary>Sana oralig'i (mahalliy kunlar, ikkalasi ham kiradi); null — chegarasiz.</summary>
    [ObservableProperty] private DateTime? _from;
    [ObservableProperty] private DateTime? _to;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))] private bool _hasMore;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string? _error;

    partial void OnEmployeeChanged(AuditEmployeeOption? value) => Changed();
    partial void OnFromChanged(DateTime? value) => Changed();
    partial void OnToChanged(DateTime? value) => Changed();

    private void Changed()
    {
        if (!_quiet)
            _ = ReloadAsync();
    }

    /// <summary>Bir nechta filtr maydonini bitta so'rov bilan o'zgartirish (yoki so'rovsiz — ro'yxat almashganda).</summary>
    private void Quietly(Action change)
    {
        _quiet = true;
        try
        {
            change();
        }
        finally
        {
            _quiet = false;
        }
    }

    /// <summary>Xodim ismlari (filtr va «Xodim» ustuni) + birinchi sahifa.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var employees = await _api.GetAsync<List<EmployeeV2Dto>>(ApiV2.Routes.Employees);
            _names = employees.ToDictionary(e => e.Id, e => e.FullName);
            var selected = Employee?.Id;
            var wanted = employees.OrderBy(e => e.FullName, NameComparer.Instance).Select(e => new AuditEmployeeOption(e.Id, e.FullName)).ToList();
            if (!EmployeeOptions.Skip(1).SequenceEqual(wanted))
            {
                while (EmployeeOptions.Count > 1)
                    EmployeeOptions.RemoveAt(1);
                foreach (var o in wanted)
                    EmployeeOptions.Add(o);
                Quietly(() => Employee = EmployeeOptions.FirstOrDefault(o => o.Id == selected) ?? EmployeeOptions[0]);
            }
        }
        catch (ServerUnavailableException)
        {
            return;
        }
        catch (ApiException ex)
        {
            Error = V2Errors.Text(ex);
            return;
        }
        await ReloadAsync();
    }

    /// <summary>Filtr o'zgardi — birinchi sahifadan.</summary>
    public Task ReloadAsync() => FetchAsync(append: false);

    [RelayCommand(CanExecute = nameof(HasMore))]
    public Task LoadMoreAsync() => FetchAsync(append: true);

    private async Task FetchAsync(bool append)
    {
        var version = ++_version;
        try
        {
            var page = await _api.GetAsync<AuditPageDto>(Query(append ? _next : null));
            if (version != _version)
                return; // keyingi filtr yutdi
            if (!append)
                Items.Clear();
            foreach (var item in page.Items)
                Items.Add(new AuditRowV2(item, item.EmployeeId is { } id ? _names.GetValueOrDefault(id) : null, _zone));
            _next = page.Next;
            _loadedMore = append;
            HasMore = page.Next is not null;
            IsEmpty = Items.Count == 0;
            Error = null;
        }
        catch (ServerUnavailableException)
        {
            // qobiq qatlami
        }
        catch (ApiException ex)
        {
            if (version == _version)
                Error = V2Errors.Text(ex);
        }
    }

    /// <summary><c>/audit?from=&amp;to=&amp;employeeId=&amp;after=&amp;limit=</c> — sana oralig'i mahalliy kun chegaralarida, <c>to</c> — keyingi kun boshi (kirmaydi).</summary>
    public string Query(string? after)
    {
        var parts = new List<string> { $"limit={_pageSize}" };
        if (From is { } f)
            parts.Add($"from={Uri.EscapeDataString(DayStart(DateOnly.FromDateTime(f)).ToString("O", CultureInfo.InvariantCulture))}");
        if (To is { } t)
            parts.Add($"to={Uri.EscapeDataString(DayStart(DateOnly.FromDateTime(t).AddDays(1)).ToString("O", CultureInfo.InvariantCulture))}");
        if (Employee?.Id is { } e)
            parts.Add($"employeeId={e}");
        if (after is not null)
            parts.Add($"after={Uri.EscapeDataString(after)}");
        return $"{ApiV2.Routes.Audit}?{string.Join('&', parts)}";
    }

    private DateTimeOffset DayStart(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, _zone.GetUtcOffset(local));
    }

    [RelayCommand]
    private void ClearFilters()
    {
        Quietly(() =>
        {
            From = null;
            To = null;
            Employee = EmployeeOptions[0];
        });
        _ = ReloadAsync();
    }

    [RelayCommand]
    private void DismissError() => Error = null;

    /// <summary>Har qanday o'zgarish auditga yoziladi — «Yana yuklash» bosilmagan bo'lsa birinchi sahifa yangilanadi; xodimlar o'zgarsa — ismlar ham.</summary>
    public Task OnNudge(SyncNudge nudge)
    {
        if (nudge.Topic is SyncTopic.Employees or SyncTopic.All)
            return LoadAsync();
        return _loadedMore ? Task.CompletedTask : ReloadAsync();
    }

    /// <summary>Til almashdi — «Barcha xodimlar» va «Nima» ustuni.</summary>
    public void RefreshTexts()
    {
        var selected = Employee?.Id;
        Quietly(() =>
        {
            EmployeeOptions[0] = new AuditEmployeeOption(null, Strings.AllEmployees);
            Employee = EmployeeOptions.FirstOrDefault(o => o.Id == selected) ?? EmployeeOptions[0];
        });
        var rows = Items.ToList();
        Items.Clear();
        foreach (var r in rows)
            Items.Add(new AuditRowV2(r.Dto, r.Employee.Length > 0 ? r.Employee : null, _zone));
    }
}
