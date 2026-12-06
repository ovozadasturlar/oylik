using System.Net;
using System.Net.Http.Json;
using Avalonia.Headless.XUnit;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Data.Sqlite;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Data;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Desktop.ViewModels;
using Oylik.Server.Tests;
using Xunit;
using ClientProtector = Oylik.Client.SecretProtector;
using DataProtector = Oylik.Data.SecretProtector;

namespace Oylik.Desktop.Tests;

/// <summary>B2.7: eski qobiq → v2 («Yangi rejimga o'tish»): protokol tekshiruvi, tasdiq (standart «Yo'q»), baza zaxiraga, server.json.</summary>
public sealed class V2SwitchTests : IAsyncLifetime
{
    private static readonly Guid ServerId = new("11111111-2222-3333-4444-555555555555");
    private readonly string _home = Path.Combine(Path.GetTempPath(), "oylik-v2switch-" + Guid.NewGuid().ToString("N"));
    private readonly SwitchDialogs _dialogs = new();
    private readonly HealthOnly _server = new();
    private AppPaths _paths = null!;
    private PayrollService _service = null!;
    private MainWindowViewModel _main = null!;
    private int _restarts;

    public async Task InitializeAsync()
    {
        _paths = new AppPaths(_home);
        _paths.EnsureCreated();
        _service = new PayrollService(_paths, TimeProvider.System);
        _main = new MainWindowViewModel(_service, _paths, _dialogs) { NoSync = true, Restart = () => _restarts++ };
        await _main.InitializeAsync();
        _main.Sync.Http = new HttpClient(_server);
        await _service.SaveServerConnectionAsync("http://192.0.2.10:5000", "https://oylik.example", DataProtector.Protect("desktop-kaliti"), ServerId);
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

    private ClientHome Home => new(_home);

    [AvaloniaFact]
    public async Task Old_server_without_v2_protocol_is_refused_without_asking()
    {
        _server.Protocol = null;
        await _main.Settings.SwitchToV2Command.ExecuteAsync(null);
        _main.Settings.ServerMessage.Should().Be(Strings.V2NotSupported);
        _dialogs.Asked.Should().BeEmpty();
        (Home.IsV2, File.Exists(_paths.Database), _restarts).Should().Be((false, true, 0));
    }

    [AvaloniaFact]
    public async Task Confirm_defaults_to_no_and_no_changes_nothing()
    {
        _dialogs.Answer = false;
        await _main.Settings.SwitchToV2Command.ExecuteAsync(null);
        _dialogs.Asked.Should().Equal(Strings.ConfirmSwitchToV2);
        _dialogs.DefaultNo.Should().Equal(true);
        (Home.IsV2, File.Exists(_paths.Database), _restarts).Should().Be((false, true, 0));
        _service.Employees.Should().NotBeNull("baza ochiq qoldi");
    }

    [AvaloniaFact]
    public async Task Yes_moves_the_database_writes_server_json_and_restarts()
    {
        var installation = _service.Settings.InstallationId;
        var protectedKey = _service.Settings.ApiKey;
        await _main.Settings.SwitchToV2Command.ExecuteAsync(null);

        _restarts.Should().Be(1);
        File.Exists(_paths.Database).Should().BeFalse("lokal baza endi ochilmaydi");
        var backup = Directory.GetDirectories(_paths.Backups, "pre-v2-*").Should().ContainSingle().Subject;
        File.Exists(Path.Combine(backup, "oylik.db")).Should().BeTrue();
        Home.IsV2.Should().BeTrue();
        var json = ServerSettings.Read(Home)!;
        json.Should().Match<ServerSettings>(s => s.LocalUrl == "http://192.0.2.10:5000" && s.GlobalUrl == "https://oylik.example"
                                                 && s.InstallationId == installation && s.ServerId == ServerId && s.DeviceName == Environment.MachineName);
        json.ProtectedApiKey.Should().Be(protectedKey, "o'sha DPAPI ko'rinishi — faylda ochiq kalit yo'q");
        json.ApiKey.Should().Be("desktop-kaliti");
        File.ReadAllText(Home.ServerFile).Should().NotContain("desktop-kaliti");
    }

    [Fact]
    public void Locked_database_is_not_moved_and_server_json_is_not_written()
    {
        _main.Sync.Stop();
        _service.Dispose();
        SqliteConnection.ClearAllPools();
        File.WriteAllText(_paths.Database + "-wal", "wal");
        var json = V2Switch.ServerJson(_service.Settings, ServerId, "PC");
        using (new FileStream(_paths.Database + "-wal", FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var act = () => V2Switch.Apply(_paths, json, new DateTimeOffset(2026, 12, 6, 18, 0, 0, TimeSpan.FromHours(5)));
            act.Should().Throw<IOException>();
        }
        File.Exists(_paths.Database).Should().BeTrue("ko'chgan oylik.db qaytarildi");
        Directory.GetDirectories(_paths.Backups, "pre-v2-*").Should().BeEmpty("bo'sh zaxira papkasi ham qolmaydi");
        Home.IsV2.Should().BeFalse();
    }

    [Fact]
    public void Keys_from_the_old_shell_are_readable_by_the_v2_client() =>
        ClientProtector.Unprotect(DataProtector.Protect("abc")).Should().Be("abc", "ikkala qobiq bir xil DPAPI formatida");

    /// <summary>Yozilgan server.json bilan v2 klient haqiqiy serverga kiradi (kalit, o'rnatma ID to'g'ri ko'chgan).</summary>
    [Fact]
    public async Task Server_json_from_old_settings_logs_in_to_a_v2_server()
    {
        using var server = new TestServer();
        var (_, installation, apiKey, password) = await server.RegisterV2Async();
        var old = new Oylik.Core.Domain.AppSettings { ServerUrl = "https://oylik.example", ApiKey = DataProtector.Protect(apiKey), InstallationId = installation };
        V2Switch.ServerJson(old, null, "PC").Write(Home);
        var settings = ServerSettings.Read(Home)!;
        await using var api = new OylikApi(settings, server.Clock, _ => server.CreateClient(), _ => server.Server.CreateHandler(), HttpTransportType.LongPolling);
        var session = await api.LoginAsync("admin", password);
        session.User.Login.Should().Be("admin");
    }

    private sealed class HealthOnly : HttpMessageHandler
    {
        public int? Protocol { get; set; } = Oylik.Contracts.V2.ApiV2.Protocol;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == Api.Routes.Health
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new HealthResponse("ok", DateTimeOffset.UtcNow, "test", ServerId, 5000, Protocol), options: Api.Json),
                }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class SwitchDialogs : IDialogs
    {
        public List<string> Asked { get; } = [];
        public List<bool> DefaultNo { get; } = [];
        public bool Answer { get; set; } = true;

        public Task<bool> ConfirmAsync(string message, string? yes = null, string? no = null, bool defaultNo = false)
        {
            Asked.Add(message);
            DefaultNo.Add(defaultNo);
            return Task.FromResult(Answer);
        }
        public Task MessageAsync(string title, string message) => Task.CompletedTask;
        public Task<int> ChooseAsync(string title, string message, params string[] options) => Task.FromResult(-1);
        public Task<string?> PickOpenExcelAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickImageAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickSaveExcelAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
        public Task ShowDialogAsync(Avalonia.Controls.Window dialog) => Task.CompletedTask;
        public Task<string[]?> PromptFieldsAsync(string title, string message, params (string Label, string Value, string? Watermark)[] fields) =>
            Task.FromResult<string[]?>(null);
        public Task<string?> PromptAsync(string title, string message, string? watermark = null) => Task.FromResult<string?>(null);
    }
}
