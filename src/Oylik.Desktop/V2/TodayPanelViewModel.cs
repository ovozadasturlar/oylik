using CommunityToolkit.Mvvm.ComponentModel;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;

namespace Oylik.Desktop.V2;

/// <summary>
/// «Bugun» paneli (TZ 8 s7, H12): Ichkarida / Ketdi / Kechikmoqda / Kelmagan — serverdagi hisob. Davomat ekranining bir qismi
/// va Qorovul rolining yagona ekrani (<see cref="V2Page.Today"/>). Vaqt bilan o'zgaradigan holatlar uchun har 60 s qayta o'qiladi.
/// </summary>
public sealed partial class TodayPanelViewModel : ObservableObject, IDisposable
{
    private readonly IOylikApi _api;
    private readonly TimeZoneInfo _zone;
    private Avalonia.Threading.DispatcherTimer? _timer;
    private TodayDto? _last;
    private int _version;

    public TodayPanelViewModel(IOylikApi api, TimeZoneInfo? zone = null)
    {
        _api = api;
        _zone = zone ?? TimeZoneInfo.Local;
    }

    /// <summary>Tarmoq filtri (Davomat ekrani beradi); null — hammasi.</summary>
    public Func<Guid, bool>? Filter { get; set; }

    /// <summary>Server vaqti bo'yicha bugungi sana (o'rnatma zonasi).</summary>
    public DateOnly? Today { get; private set; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private int _insideCount;
    [ObservableProperty] private int _leftCount;
    [ObservableProperty] private int _lateCount;
    [ObservableProperty] private int _absentCount;
    [ObservableProperty] private string _insideNames = "";
    [ObservableProperty] private string _leftNames = "";
    [ObservableProperty] private string _lateNames = "";
    [ObservableProperty] private string _absentNames = "";
    [ObservableProperty] private string? _error;

    public async Task LoadAsync()
    {
        var version = ++_version;
        try
        {
            var today = await _api.GetAsync<TodayDto>(ApiV2.Routes.AttendanceToday);
            if (version != _version)
                return;
            _last = today;
            Error = null;
            Build();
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
        StartTimer();
    }

    public Task OnNudge(SyncNudge nudge) =>
        nudge.Topic is SyncTopic.Events or SyncTopic.Employees or SyncTopic.Schedules or SyncTopic.Settings or SyncTopic.All
            ? LoadAsync()
            : Task.CompletedTask;

    /// <summary>Filtr yoki til almashdi — qayta so'rovsiz.</summary>
    public void Build()
    {
        if (_last is not { } t)
            return;
        Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t.AsOf, _zone).DateTime);
        Title = Strings.TodayTitle(Today.Value);
        List<TodayEmployeeDto> Of(IReadOnlyList<TodayEmployeeDto> list) => [.. list.Where(e => Filter?.Invoke(e.EmployeeId) ?? true)];
        var inside = Of(t.Inside);
        var left = Of(t.Left);
        var late = Of(t.Late);
        var absent = Of(t.Absent);
        InsideCount = inside.Count;
        LeftCount = left.Count;
        LateCount = late.Count;
        AbsentCount = absent.Count;
        InsideNames = string.Join(", ", inside.Select(e =>
            $"{e.FullName} {Local(e.Since)}{(e.Minutes is { } m && m > 0 ? $" ({Strings.StatusLateMark(m)})" : "")}"));
        LeftNames = string.Join(", ", left.Select(e => $"{e.FullName} {Local(e.Since)}"));
        LateNames = string.Join(", ", late.Select(e => $"{e.FullName} ({e.Minutes ?? 0} {Strings.MinutesShort})"));
        AbsentNames = string.Join(", ", absent.Select(e => e.FullName));
    }

    private string Local(DateTimeOffset? at) => at is { } v ? TimeZoneInfo.ConvertTime(v, _zone).ToString("HH:mm") : "";

    private void StartTimer()
    {
        if (_timer is not null || _disposed)
            return;
        _timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _timer.Tick += (_, _) => _ = LoadAsync();
        _timer.Start();
    }

    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        _timer?.Stop();
        _timer = null;
    }
}
