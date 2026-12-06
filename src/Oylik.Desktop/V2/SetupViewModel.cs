using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Client;
using Oylik.Client.Connection;
using Oylik.Contracts;
using Oylik.Contracts.V2;
using Oylik.Desktop.Resources;

namespace Oylik.Desktop.V2;

/// <summary>
/// B2.7 yangi o'rnatish (server.json ham, lokal baza ham yo'q) — birinchi ekran: manzillar (6.1: lokal + global, «Tekshirish» —
/// ikkalasi bitta server va v2 protokoli), so'ng «Mavjud o'rnatmaga ulanish» (asosiy kompyuter ID + JOIN kodi) yoki «Ro'yxatdan
/// o'tish» (ro'yxat kaliti → yangi o'rnatma; admin paroli BIR MARTA ko'rsatiladi). Natija — server.json (kalit DPAPI) → kirish oynasi.
/// </summary>
public sealed partial class SetupViewModel : ObservableObject
{
    private readonly ClientHome _home;
    private readonly Func<string, HttpClient?>? _http;
    private readonly string _deviceName;
    private readonly TimeProvider _clock;

    public SetupViewModel(ClientHome home, Func<string, HttpClient?>? http = null, string? deviceName = null, TimeProvider? clock = null)
    {
        _home = home;
        _http = http;
        _deviceName = deviceName ?? Environment.MachineName;
        _clock = clock ?? TimeProvider.System;
        HasLegacyDatabase = LegacyDatabase.Exists(home);
    }

    /// <summary>B2.8: eski lokal baza (oylik.db) qolgan — ogohlantirish; ulangach zaxiraga ko'chiriladi.</summary>
    public bool HasLegacyDatabase { get; }

    /// <summary>Ko'chirilgan eski baza papkasi (ulangach); xato bo'lsa — null va <see cref="Message"/>.</summary>
    public string? LegacyBackupFolder { get; private set; }

    [ObservableProperty] private string _localUrl = "";
    [ObservableProperty] private string _globalUrl = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRegister), nameof(SubmitText))]
    private bool _isJoin = true;

    public bool IsRegister
    {
        get => !IsJoin;
        set => IsJoin = !value;
    }

    [ObservableProperty] private string _installationIdText = "";
    [ObservableProperty] private string _joinCode = "";
    [ObservableProperty] private string _registrationKey = "";
    [ObservableProperty] private string _companyName = "";

    /// <summary>Xato yoki holat (qizil).</summary>
    [ObservableProperty] private string? _message;

    /// <summary>«Tekshirish» natijasi (yashil).</summary>
    [ObservableProperty] private string? _checkResult;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(SubmitCommand))]
    private bool _isBusy;

    /// <summary>Ro'yxatdan o'tgach — admin paroli (faqat ekranda; hech qayerga yozilmaydi).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPassword), nameof(IsForm))] private string? _adminPassword;

    public bool HasPassword => AdminPassword is not null;
    public bool IsForm => AdminPassword is null;

    public string SubmitText => IsJoin ? Strings.SetupJoin : Strings.SetupRegister;

    /// <summary>Ro'yxatdan o'tgan o'rnatmaning birinchi login'i (server shunday yaratadi).</summary>
    public const string AdminLogin = "admin";

    public string PasswordHint => Strings.SetupPasswordHint(AdminLogin);

    /// <summary>Tayyor: server.json yozildi — qobiq kirish oynasini ochadi.</summary>
    public event Action? Completed;

    /// <summary>
    /// Reja §3.6: yangi o'rnatma tasodifan yaratilmasin — ro'yxatdan o'tishdan oldin ogohlantirish + tasdiq (standart «Yo'q»).
    /// App beradi (Dialogs.ConfirmAsync, defaultNo); null — so'ralmaydi (faqat test).
    /// </summary>
    public Func<string, Task<bool>>? ConfirmNewInstallation { get; set; }

    /// <summary>Parolni buferga (App beradi; testda soxtasi).</summary>
    public Func<string, Task>? CopyToClipboard { get; set; }

    private bool CanRun => !IsBusy;

    private sealed record Verified(string? Local, string? Global, Guid? ServerId);

    /// <summary>6.1: kiritilgan manzillar — format, javob, bitta server, v2 protokoli. null — to'xtash (xabar <see cref="Message"/>da).</summary>
    private async Task<Verified?> VerifyAsync()
    {
        Message = null;
        CheckResult = null;
        string? Clean(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var local = Clean(LocalUrl);
        var global = Clean(GlobalUrl);
        if (local is null && global is null)
        {
            Message = Strings.ServerUrlRequired;
            return null;
        }
        if ((local is not null && !ServerClient.IsValidUrl(local)) || (global is not null && !ServerClient.IsValidUrl(global)))
        {
            Message = Strings.ServerUrlInvalid;
            return null;
        }
        local = local is null ? null : ServerClient.NormalizeUrl(local);
        global = global is null ? null : ServerClient.NormalizeUrl(global);

        string? lastError = null;
        async Task<HealthResponse?> Probe(string? url)
        {
            if (url is null)
                return null;
            try
            {
                return await ServerConnection.ProbeAsync(url, _http);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerException or JsonException)
            {
                lastError = ex.Message;
                return null;
            }
        }
        var localProbe = Probe(local);
        var globalProbe = Probe(global);
        var (localHealth, globalHealth) = (await localProbe, await globalProbe);
        if (localHealth is not null && globalHealth is not null && localHealth.ServerId != globalHealth.ServerId)
        {
            Message = Strings.ServerAddressesDiffer;
            return null;
        }
        if ((localHealth ?? globalHealth) is not { } health)
        {
            Message = Strings.ServerUnreachable(lastError ?? "");
            return null;
        }
        if (health.Protocol != ApiV2.Protocol)
        {
            Message = Strings.V2NotSupported;
            return null;
        }
        CheckResult = Strings.SetupCheckOk(local is null ? null : localHealth is not null, global is null ? null : globalHealth is not null);
        return new Verified(local, global, health.ServerId);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task CheckAsync()
    {
        IsBusy = true;
        try
        {
            await VerifyAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task SubmitAsync()
    {
        // Tez tekshiruvlar — serverga murojaatsiz
        Guid installationId = Guid.Empty;
        if (IsJoin)
        {
            if (!Guid.TryParse(InstallationIdText.Trim(), out installationId) || installationId == Guid.Empty)
            {
                Message = Strings.JoinInstallationIdInvalid;
                return;
            }
            if (JoinCode.Trim().Length == 0)
            {
                Message = Strings.JoinCodeRequired;
                return;
            }
        }
        else if (RegistrationKey.Trim().Length == 0)
        {
            Message = Strings.RegistrationKeyRequired;
            return;
        }

        IsBusy = true;
        try
        {
            if (await VerifyAsync() is not { } server)
                return;
            if (!IsJoin && ConfirmNewInstallation is { } confirm && !await confirm(Strings.ConfirmNewInstallation))
                return;
            using var connection = new ServerConnection(server.Local, server.Global, null, http: _http,
                options: new ServerConnectionOptions { KnownServerId = server.ServerId });
            ServerSettings settings;
            string? adminPassword = null;
            if (IsJoin)
            {
                var res = await connection.RunAsync(c => c.JoinAsync(installationId, JoinCode.Trim(), _deviceName));
                settings = ServerSettings.Create(server.Local, server.Global, res.ApiKey, res.InstallationId, server.ServerId, _deviceName);
            }
            else
            {
                var name = string.IsNullOrWhiteSpace(CompanyName) ? _deviceName : CompanyName.Trim();
                var res = await connection.RunAsync(c => c.RegisterAsync(name, RegistrationKey.Trim(), Guid.NewGuid()));
                settings = ServerSettings.Create(server.Local, server.Global, res.ApiKey, res.InstallationId, server.ServerId, _deviceName);
                adminPassword = res.AdminPassword;
            }
            settings.Write(_home);
            MoveLegacyDatabase();
            RegistrationKey = "";
            JoinCode = "";
            if (adminPassword is not null)
            {
                // Kirish oynasida «admin» tayyor turadi; parol — faqat shu ekranda
                (UiSettings.Read(_home) with { LastLogin = AdminLogin }).Write(_home);
                AdminPassword = adminPassword;
                return;
            }
            Completed?.Invoke();
        }
        catch (ServerException ex)
        {
            Message = (IsJoin, ex.Status) switch
            {
                (true, HttpStatusCode.BadRequest) when ex.Code == ProblemCodes.JoinKindMismatch => Strings.JoinCodeIsForAgent,
                (true, HttpStatusCode.BadRequest or HttpStatusCode.NotFound) => Strings.JoinCodeWrong,
                (true, HttpStatusCode.Conflict) => Strings.JoinCodeUsed,
                (true, HttpStatusCode.Gone) => Strings.JoinCodeExpired,
                (true, HttpStatusCode.TooManyRequests) => Strings.JoinTooManyAttempts,
                (false, HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) => Strings.RegistrationKeyWrong,
                (false, HttpStatusCode.Conflict) => Strings.InstallationAlreadyRegistered,
                _ => Strings.ServerUnreachable(ex.Message),
            };
        }
        catch (ServerIdentityException ex)
        {
            Message = Strings.ServerAddressForeign(ex.Url);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Message = Strings.ServerUnreachable(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Eski bazani zaxiraga (server.json yozilgandan keyin — ulanish asosiy; ko'chmasa ham v2 ishlaydi, baza shunchaki o'qilmaydi).
    /// </summary>
    private void MoveLegacyDatabase()
    {
        if (!HasLegacyDatabase)
            return;
        try
        {
            LegacyBackupFolder = LegacyDatabase.MoveToBackup(_home, _clock.GetLocalNow());
            Serilog.Log.Information("Eski baza zaxiraga ko'chirildi: {Folder}", LegacyBackupFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Eski baza ko'chmadi");
        }
    }

    [RelayCommand]
    private async Task CopyPassword()
    {
        if (AdminPassword is { } p && CopyToClipboard is { } copy)
            await copy(p);
    }

    /// <summary>«Yozib oldim — davom etish»: parol xotiradan o'chadi, kirish oynasi.</summary>
    [RelayCommand]
    private void Continue()
    {
        AdminPassword = null;
        Completed?.Invoke();
    }

    /// <summary>Til almashdi — tugma matni.</summary>
    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(SubmitText));
        OnPropertyChanged(nameof(PasswordHint));
    }
}
