using System.Net.Http.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Oylik.Client;
using Oylik.Contracts;
using Oylik.Desktop.Resources;
using Oylik.Desktop.V2;
using Oylik.Server.Tests;
using Xunit;

namespace Oylik.Desktop.Tests;

/// <summary>B2.7: yangi o'rnatish ekrani — manzil tekshiruvi (6.1), JOIN / ro'yxatdan o'tish → server.json → kirish.</summary>
public sealed class V2SetupTests : IDisposable
{
    private const string Url = "https://oylik.example";
    private readonly TestServer _server = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-setup-" + Guid.NewGuid().ToString("N"));
    private ClientHome Home => new(_root);

    public void Dispose()
    {
        _server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private SetupViewModel Vm() => new(Home, _ => _server.CreateClient(), "Kassa-PC") { GlobalUrl = Url };

    private async Task<UserSession> LoginAsync(string login, string password)
    {
        var api = new OylikApi(ServerSettings.Read(Home)!, _server.Clock, _ => _server.CreateClient(), _ => _server.Server.CreateHandler(), HttpTransportType.LongPolling);
        return await api.LoginAsync(login, password);
    }

    [Fact]
    public async Task Check_reports_found_server_and_rejects_bad_input()
    {
        var vm = Vm();
        await vm.CheckCommand.ExecuteAsync(null);
        vm.Message.Should().BeNull();
        vm.CheckResult.Should().Be(Strings.SetupCheckOk(null, true));

        vm.GlobalUrl = "";
        await vm.CheckCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.ServerUrlRequired);
        vm.CheckResult.Should().BeNull();

        vm.GlobalUrl = "ftp://x";
        await vm.CheckCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.ServerUrlInvalid);
        Home.IsV2.Should().BeFalse();
    }

    [Fact]
    public async Task Server_without_v2_protocol_is_refused()
    {
        var vm = new SetupViewModel(Home, _ => new HttpClient(new OldHealth()), "PC") { GlobalUrl = Url, IsJoin = false, RegistrationKey = "k" };
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.V2NotSupported);
        Home.IsV2.Should().BeFalse();
    }

    [Fact]
    public async Task Register_writes_server_json_shows_password_once_and_prefills_admin()
    {
        var vm = Vm();
        var completed = 0;
        vm.Completed += () => completed++;
        vm.IsRegister = true;
        vm.CompanyName = "Sinov korxona";

        vm.RegistrationKey = "notogri";
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.RegistrationKeyWrong);
        Home.IsV2.Should().BeFalse();

        vm.RegistrationKey = TestServer.RegistrationKey;
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().BeNull();
        var password = vm.AdminPassword;
        password.Should().NotBeNullOrEmpty();
        (vm.HasPassword, vm.IsForm, completed, vm.RegistrationKey).Should().Be((true, false, 0, ""));
        Home.IsV2.Should().BeTrue();
        File.ReadAllText(Home.ServerFile).Should().NotContain(password!, "parol hech qayerga yozilmaydi");
        Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Should().NotContain(f => File.ReadAllText(f).Contains(password!));
        UiSettings.Read(Home).LastLogin.Should().Be("admin");
        ServerSettings.Read(Home)!.Should().Match<ServerSettings>(s => s.GlobalUrl == Url && s.LocalUrl == null && s.DeviceName == "Kassa-PC" && s.ServerId != null);

        var copied = new List<string>();
        vm.CopyToClipboard = t => { copied.Add(t); return Task.CompletedTask; };
        await vm.CopyPasswordCommand.ExecuteAsync(null);
        copied.Should().Equal(password);

        vm.ContinueCommand.Execute(null);
        (vm.AdminPassword, completed).Should().Be(((string?)null, 1));
        (await LoginAsync("admin", password!)).User.Login.Should().Be("admin");
    }

    /// <summary>B2.8: eski lokal baza qolgan — ogohlantirish; ulangach baza (+ -wal) backups\pre-v2-… ga ko'chadi, o'chirilmaydi.</summary>
    [Fact]
    public async Task Legacy_database_is_warned_about_and_moved_to_backups_after_joining()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "oylik.db"), "eski");
        File.WriteAllText(Path.Combine(_root, "oylik.db-wal"), "wal");
        var (main, installation, _, _) = await _server.RegisterV2Async();
        var vm = new SetupViewModel(Home, _ => _server.CreateClient(), "Kassa-PC", _server.Clock) { GlobalUrl = Url };
        vm.HasLegacyDatabase.Should().BeTrue();
        new SetupViewModel(new ClientHome(Path.Combine(_root, "bosh"))).HasLegacyDatabase.Should().BeFalse();

        vm.InstallationIdText = installation.ToString();
        vm.JoinCode = "000000";
        await vm.SubmitCommand.ExecuteAsync(null);
        File.Exists(Path.Combine(_root, "oylik.db")).Should().BeTrue("ulanmadi — baza joyida");

        var res = await (await _server.AdminAsync(main)).PostAsync(Api.Routes.JoinCodes(installation), null); // B4 (1b): admin sessiyasi
        vm.JoinCode = (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().BeNull();

        File.Exists(Path.Combine(_root, "oylik.db")).Should().BeFalse();
        var folder = vm.LegacyBackupFolder!;
        Path.GetFileName(folder).Should().Be($"pre-v2-{_server.Clock.GetLocalNow():yyyyMMdd-HHmmss}");
        Path.GetDirectoryName(folder).Should().Be(Path.Combine(_root, "backups"));
        Directory.GetFiles(folder).Select(Path.GetFileName).Should().BeEquivalentTo("oylik.db", "oylik.db-wal");
        File.ReadAllText(Path.Combine(folder, "oylik.db")).Should().Be("eski");
        Home.IsV2.Should().BeTrue();
    }

    [Fact]
    public void Locked_legacy_file_is_rolled_back()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "oylik.db"), "eski");
        File.WriteAllText(Path.Combine(_root, "oylik.db-wal"), "wal");
        using (new FileStream(Path.Combine(_root, "oylik.db-wal"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var act = () => LegacyDatabase.MoveToBackup(Home, _server.Clock.GetLocalNow());
            act.Should().Throw<IOException>();
        }
        File.Exists(Path.Combine(_root, "oylik.db")).Should().BeTrue();
        Directory.GetDirectories(Path.Combine(_root, "backups")).Should().BeEmpty();
        LegacyDatabase.MoveToBackup(new ClientHome(Path.Combine(_root, "bosh")), _server.Clock.GetLocalNow()).Should().BeNull();
    }

    /// <summary>Reja §3.6: yangi o'rnatma faqat ogohlantirish + tasdiqdan keyin; «Yo'q» — serverga hech narsa yuborilmaydi.</summary>
    [Fact]
    public async Task New_installation_needs_confirmation()
    {
        var asked = new List<string>();
        var answer = false;
        var vm = Vm();
        vm.IsRegister = true;
        vm.RegistrationKey = TestServer.RegistrationKey;
        vm.ConfirmNewInstallation = text => { asked.Add(text); return Task.FromResult(answer); };

        await vm.SubmitCommand.ExecuteAsync(null);
        asked.Should().Equal(Strings.ConfirmNewInstallation);
        (Home.IsV2, vm.HasPassword).Should().Be((false, false));

        answer = true;
        await vm.SubmitCommand.ExecuteAsync(null);
        (Home.IsV2, vm.HasPassword).Should().Be((true, true));
    }

    [Fact]
    public async Task Join_with_main_computer_id_and_code_gets_own_key()
    {
        var (main, installation, _, password) = await _server.RegisterV2Async();
        var vm = Vm();
        var completed = 0;
        vm.Completed += () => completed++;
        vm.ConfirmNewInstallation = _ => throw new InvalidOperationException("JOIN — standart yo'l, tasdiq so'ralmaydi");

        vm.InstallationIdText = "x";
        vm.JoinCode = "123456";
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.JoinInstallationIdInvalid);

        vm.InstallationIdText = installation.ToString();
        vm.JoinCode = "";
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.JoinCodeRequired);

        vm.JoinCode = "000000";
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.JoinCodeWrong);
        Home.IsV2.Should().BeFalse();

        // B4 (1c/1g): agent kodi kompyuterda — aniq sabab (JOIN_KIND_MISMATCH), kod ishlatilmaydi
        var agentCode = await (await _server.AdminAsync(main)).PostAsJsonAsync(Api.Routes.JoinCodes(installation),
            new CreateJoinCodeRequest(ClientKind.Agent), Api.Json);
        vm.JoinCode = (await agentCode.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.Message.Should().Be(Strings.JoinCodeIsForAgent);
        Home.IsV2.Should().BeFalse();

        var res = await (await _server.AdminAsync(main)).PostAsync(Api.Routes.JoinCodes(installation), null); // B4 (1b): admin sessiyasi
        res.EnsureSuccessStatusCode();
        vm.JoinCode = (await res.Content.ReadFromJsonAsync<JoinCodeResponse>(Api.Json))!.Code;
        await vm.SubmitCommand.ExecuteAsync(null);

        vm.Message.Should().BeNull();
        (completed, vm.HasPassword).Should().Be((1, false));
        var json = ServerSettings.Read(Home)!;
        json.InstallationId.Should().Be(installation);
        (await LoginAsync("admin", password)).User.Login.Should().Be("admin");
    }

    [AvaloniaTheory]
    [InlineData("uz-Latn")]
    [InlineData("uz-Cyrl")]
    [InlineData("ru")]
    public void Window_texts_fit(string lang)
    {
        Strings.SetLanguage(UiLanguages.Parse(lang));
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "oylik.db"), ""); // eski baza ogohlantirishi ham ko'rinadi (eng uzun holat)
        try
        {
            foreach (var mode in new[] { "join", "register", "password" })
            {
                var vm = new SetupViewModel(Home)
                {
                    IsJoin = mode == "join", Message = Strings.ServerAddressesDiffer, CheckResult = Strings.SetupCheckOk(true, false),
                    AdminPassword = mode == "password" ? "Xk7-pQ2m-9vRt" : null,
                };
                var window = new SetupWindow { DataContext = vm };
                window.Show();
                for (var i = 0; i < 3; i++)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                }
                var checkedBlocks = 0;
                foreach (var tb in window.GetVisualDescendants().OfType<TextBlock>()
                             .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.TextWrapping == Avalonia.Media.TextWrapping.NoWrap
                                         && t.TextTrimming == Avalonia.Media.TextTrimming.None && !t.Classes.Contains("h1")))
                {
                    if (tb.FindAncestorOfType<TextBox>() is not null)
                        continue;
                    Measure.TextWidth(tb.Text!, tb.FontSize, tb.FontWeight)
                        .Should().BeLessThanOrEqualTo(tb.Bounds.Width - tb.Padding.Left - tb.Padding.Right + 0.5, $"{lang}/{mode}: «{tb.Text}»");
                    if (tb.FindAncestorOfType<Button>() is { } button)
                        tb.TranslatePoint(new Avalonia.Point(tb.Bounds.Width, 0), button)!.Value.X
                            .Should().BeLessThanOrEqualTo(button.Bounds.Width + 0.5, $"{lang}/{mode}: «{tb.Text}» tugmada");
                    checkedBlocks++;
                }
                checkedBlocks.Should().BeGreaterThan(mode == "password" ? 2 : 4, mode);
                window.FindControl<Border>("LegacyWarning")!.IsEffectivelyVisible.Should().BeTrue();
                // Gorizontal aylantirish yo'q — karta oynaga sig'adi
                window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("card")).Bounds.Width.Should().BeLessThanOrEqualTo(window.Bounds.Width);
                window.Close();
            }
        }
        finally
        {
            Strings.SetLanguage(UiLanguage.UzLatn);
        }
    }

    private sealed class OldHealth : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new HealthResponse("ok", DateTimeOffset.UtcNow, "old", Guid.NewGuid(), 5000, null), options: Api.Json),
            });
    }
}
