using Avalonia.Headless.XUnit;
using Microsoft.Data.Sqlite;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.ViewModels;

namespace Oylik.Desktop.Tests;

/// <summary>Bosqich 4: Sozlamalar → Server — real-time/polling sozlamalari va 🟢/🟡/🔴 ko'rsatkichi.</summary>
public sealed class RealtimeSettingsTests : IAsyncLifetime
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-realtime-ui-tests-" + Guid.NewGuid().ToString("N"));
    private PayrollService _service = null!;
    private MainWindowViewModel _main = null!;

    public async Task InitializeAsync()
    {
        var paths = new AppPaths(_home);
        paths.EnsureCreated();
        _service = new PayrollService(paths, TimeProvider.System);
        _main = new MainWindowViewModel(_service, paths) { NoSync = true };
        await _main.InitializeAsync();
        _main.Settings.Load();
    }

    public Task DisposeAsync()
    {
        _main.Dispose();
        _service.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    [AvaloniaFact]
    public void Defaults_are_loaded_from_settings()
    {
        var s = _main.Settings;
        s.RealtimeEnabled.Should().BeTrue();
        s.PollingEnabled.Should().BeTrue();
        s.PollingIntervalSeconds.Should().Be(AppSettings.DefaultPollingSeconds);
        s.PollingOnlyWhenDisconnected.Should().BeTrue();
        s.PollingIntervalHint.Should().Contain("5").And.Contain("3600");
    }

    [AvaloniaFact]
    public async Task Changes_are_saved_immediately_and_interval_is_clamped()
    {
        var s = _main.Settings;
        s.RealtimeEnabled = false;
        s.PollingOnlyWhenDisconnected = false;
        s.PollingIntervalSeconds = 2; // < 5 — chegaraga
        await s.SaveRealtimeAsync();
        s.PollingIntervalSeconds.Should().Be(AppSettings.MinPollingSeconds);
        _service.Settings.RealtimeEnabled.Should().BeFalse();
        _service.Settings.PollingOnlyWhenDisconnected.Should().BeFalse();
        _service.Settings.PollingIntervalSeconds.Should().Be(AppSettings.MinPollingSeconds);

        s.PollingIntervalSeconds = 99_999;
        await s.SaveRealtimeAsync();
        _service.Settings.PollingIntervalSeconds.Should().Be(AppSettings.MaxPollingSeconds);

        s.PollingIntervalSeconds = null; // bo'sh maydon — standart
        await s.SaveRealtimeAsync();
        _service.Settings.PollingIntervalSeconds.Should().Be(AppSettings.DefaultPollingSeconds);

        s.PollingEnabled = false;
        await s.SaveRealtimeAsync();
        _service.Settings.PollingEnabled.Should().BeFalse();

        // Bazadan qayta o'qilganda ham saqlangan (agent shu qatorni o'qiydi)
        s.Load();
        s.RealtimeEnabled.Should().BeFalse();
        s.PollingEnabled.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false, RealtimeState.Off, SyncIndicator.None)]
    [InlineData(true, false, RealtimeState.Connected, SyncIndicator.Offline)]
    [InlineData(true, true, RealtimeState.Connected, SyncIndicator.Realtime)]
    [InlineData(true, true, RealtimeState.Disconnected, SyncIndicator.Polling)]
    [InlineData(true, true, RealtimeState.Off, SyncIndicator.Polling)]
    public void Indicator_reflects_connection_and_hub(bool configured, bool connected, RealtimeState realtime, SyncIndicator expected) =>
        SyncService.IndicatorOf(configured, connected, realtime).Should().Be(expected);

    [AvaloniaFact]
    public void Not_configured_server_shows_no_indicator()
    {
        _main.Sync.UpdateStatus();
        _main.Sync.Indicator.Should().Be(SyncIndicator.None);
        _main.Sync.IsRealtimeIndicator.Should().BeFalse();
        _main.Sync.IsPollingIndicator.Should().BeFalse();
        _main.Sync.IsOfflineIndicator.Should().BeFalse();
    }

    // Agent tray indikatori (SyncIndicatorOf/AgentRealtimeLine) — AgentStringsTests (Agent loyihasi).
}
