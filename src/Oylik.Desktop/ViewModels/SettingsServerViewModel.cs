using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oylik.Contracts;
using Oylik.Core.Domain;
using Oylik.Data;
using Oylik.Desktop.Resources;
using Oylik.Desktop.Services;
using Oylik.Data.Sync;
using Oylik.Desktop.Views;
using Serilog;

namespace Oylik.Desktop.ViewModels;

public sealed class DeviceItem(Device device, Func<Device, Task> deactivate)
{
    public Device Device { get; } = device;
    public string Name => Device.Name;
    public string PairedText => Strings.DevicePaired(Device.PairedAt.ToLocalTime());
    public string LastSeenText => Device.LastSeenAt is { } at ? Strings.DeviceLastSeen(at.ToLocalTime()) : "";
    public bool IsActive => Device.IsActive;
    public string StateText => Device.IsActive ? Strings.DeviceActive : Strings.DeviceInactive;
    public IAsyncRelayCommand DeactivateCommand { get; } = new AsyncRelayCommand(() => deactivate(device));
}

/// <summary>5.6 (2-bosqich): Server URL, [Serverga ulash], [QR ko'rsatish], bog'langan qurilmalar.</summary>
public sealed partial class SettingsViewModel
{
    [ObservableProperty] private string _localServerUrl = "";
    [ObservableProperty] private string _globalServerUrl = "";
    [ObservableProperty] private string _registrationKey = "";

    /// <summary>Tiklash: desktop bazasi yo'qolgan — serverdagi mavjud o'rnatma ID'si (ixtiyoriy; bo'sh — o'z ID bilan).</summary>
    [ObservableProperty] private string _restoreInstallationId = "";
    [ObservableProperty] private bool _isConnecting;
    [ObservableProperty] private string? _serverMessage;
    [ObservableProperty] private bool _isServerConfigured;

    public ObservableCollection<DeviceItem> Devices { get; } = [];
    public SyncService Sync => Main.Sync;

    // ---------- Bosqich 4: real-time + polling ----------
    [ObservableProperty] private bool _realtimeEnabled;
    [ObservableProperty] private bool _pollingEnabled;
    [ObservableProperty] private decimal? _pollingIntervalSeconds;
    [ObservableProperty] private bool _pollingOnlyWhenDisconnected;

    public int MinPollingSeconds => AppSettings.MinPollingSeconds;
    public int MaxPollingSeconds => AppSettings.MaxPollingSeconds;
    public string PollingIntervalHint => Strings.PollingIntervalRange(AppSettings.MinPollingSeconds, AppSettings.MaxPollingSeconds);

    private void LoadServer()
    {
        var s = Main.Service.Settings;
        LocalServerUrl = s.LocalServerUrl ?? "";
        GlobalServerUrl = s.ServerUrl ?? "";
        RealtimeEnabled = s.RealtimeEnabled;
        PollingEnabled = s.PollingEnabled;
        PollingIntervalSeconds = s.PollingIntervalSeconds;
        PollingOnlyWhenDisconnected = s.PollingOnlyWhenDisconnected;
        Main.Sync.UpdateStatus(); // 🟢/🟡/🔴 va holat matni joriy sozlamaga mos
        RefreshServer();
        if (Main.Sync.IsKeyForeign)
            ServerMessage = Strings.ApiKeyForeignUser;
    }

    partial void OnRealtimeEnabledChanged(bool value) => _ = SaveRealtimeAsync();
    partial void OnPollingEnabledChanged(bool value) => _ = SaveRealtimeAsync();
    partial void OnPollingIntervalSecondsChanged(decimal? value) => _ = SaveRealtimeAsync();
    partial void OnPollingOnlyWhenDisconnectedChanged(bool value) => _ = SaveRealtimeAsync();

    /// <summary>Darhol saqlanadi va qo'llanadi (sinxron → hub ochiladi/yopiladi, yangi ritm). Agent buni bazadan oladi.</summary>
    public async Task SaveRealtimeAsync()
    {
        if (_loading || !Main.IsReady)
            return;
        var seconds = (int)Math.Clamp(PollingIntervalSeconds ?? AppSettings.DefaultPollingSeconds,
            AppSettings.MinPollingSeconds, AppSettings.MaxPollingSeconds);
        if (PollingIntervalSeconds != seconds)
        {
            PollingIntervalSeconds = seconds; // validatsiya: chegaradan tashqari/bo'sh — chegaraga (qayta chaqiriladi)
            return;
        }
        var s = Main.Service.Settings;
        if (s.RealtimeEnabled == RealtimeEnabled && s.PollingEnabled == PollingEnabled
            && s.PollingIntervalSeconds == seconds && s.PollingOnlyWhenDisconnected == PollingOnlyWhenDisconnected)
            return;
        await Main.RunAsync(() => Main.Service.SaveSettingsAsync(x =>
        {
            x.RealtimeEnabled = RealtimeEnabled;
            x.PollingEnabled = PollingEnabled;
            x.PollingIntervalSeconds = seconds;
            x.PollingOnlyWhenDisconnected = PollingOnlyWhenDisconnected;
        }));
        Main.Sync.ApplyPollingSettings();
    }

    /// <summary>6.1: fon qidiruvi lokal manzilni yangiladi (sozlamaga saqlangan) — maydon ko'rsatsin.</summary>
    public void OnLocalServerUrlFound(string url)
    {
        LocalServerUrl = url;
        ServerMessage = Strings.LocalServerFound(url);
    }

    /// <summary>6.1 tekshiruv natijasi: (qidiruvdan keyingi) manzillar, server ID (bilinmasa — null), boshqa serverga o'tish tasdiqlandimi.</summary>
    private sealed record VerifiedServer(string? Local, string? Global, Guid? ServerId, bool Switched);

    private Func<string, HttpClient?>? TestHttp => Main.Sync.Http is { } test ? _ => test : null;

    /// <summary>
    /// 6.1 [Tekshirish]/[Serverga ulash]: ikkala manzilga health. Ikkalasi tirik va ID boshqa-boshqa — saqlanmaydi.
    /// Lokal javob bermasa (yoki kiritilmagan) va IP bo'lsa — LAN'dan ID bo'yicha qidiriladi, topilsa lokalga yoziladi.
    /// Eslab qolingandan boshqa server — tasdiq (standart «Yo'q»). null — to'xtash (xabar ServerMessage'da).
    /// </summary>
    private async Task<VerifiedServer?> VerifyServerAsync(string? local, string? global)
    {
        var known = Main.Service.Settings.ServerId;
        async Task<HealthResponse?> Probe(string? url)
        {
            if (url is null)
                return null;
            try
            {
                return await ServerConnection.ProbeAsync(url, TestHttp);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerException or JsonException)
            {
                Log.Information("Server manzili javob bermadi: {Url} — {Error}", url, ex.Message);
                return null;
            }
        }
        var localProbe = Probe(local);
        var globalProbe = Probe(global);
        var localHealth = await localProbe;
        var globalHealth = await globalProbe;
        if (localHealth is not null && globalHealth is not null && localHealth.ServerId != globalHealth.ServerId)
        {
            ServerMessage = Strings.ServerAddressesDiffer;
            return null;
        }
        var health = localHealth ?? globalHealth;
        var alive = health is not null;
        var id = health?.ServerId;

        // Manzilni o'zi topish: lokal javob bermadi yoki yozilmagan (faqat global) — ID bo'yicha LAN qidiruvi (cheklovsiz)
        if (localHealth is null && (id ?? known) is { } target && Main.Sync.Discovery is { } discovery && ServerDiscovery.IsReplaceable(local))
        {
            if (await discovery.FindAsync(target, ServerDiscovery.PortFor(health?.LanPort, local), force: true) is { } found)
            {
                Log.Information("Lokal server topildi: {Url}", found);
                local = found;
                LocalServerUrl = found;
                id = target;
                alive = true;
            }
        }

        var switched = false;
        if (alive && known is not null && id != known)
        {
            if (!await Main.Dialogs.ConfirmAsync(Strings.ConfirmSwitchServer, defaultNo: true))
            {
                ServerMessage = Strings.ServerSwitchCancelled;
                return null;
            }
            switched = true;
        }
        return new VerifiedServer(local, global, alive ? id : known, switched);
    }

    public void RefreshServer()
    {
        // #5: saqlangan kalit bo'lsa (ochilmasa ham) — ro'yxat/ulanish formasi ko'rinmaydi, faqat manzil saqlash va qayta urinish
        IsServerConfigured = Main.Sync.HasServerSettings;
        OnPropertyChanged(nameof(PollingIntervalHint)); // til almashganda
        Devices.Clear();
        foreach (var d in Main.Service.Devices.OrderByDescending(d => d.IsActive).ThenBy(d => d.PairedAt))
            Devices.Add(new DeviceItem(d, DeactivateAsync));
    }

    /// <summary>
    /// Kalit berilgan bo'lsa — ro'yxatdan o'tish (o'z InstallationId bilan). Kalit bo'sh va API kalit bor bo'lsa —
    /// faqat yangi URL tekshirilib saqlanadi (server ko'chirilganda).
    /// </summary>
    [RelayCommand]
    private async Task ConnectAsync()
    {
        ServerMessage = null;
        string? Clean(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var local = Clean(LocalServerUrl);
        var global = Clean(GlobalServerUrl);
        if (local is null && global is null)
        {
            ServerMessage = Strings.ServerUrlRequired;
            return;
        }
        if ((local is not null && !ServerClient.IsValidUrl(local)) || (global is not null && !ServerClient.IsValidUrl(global)))
        {
            ServerMessage = Strings.ServerUrlInvalid;
            return;
        }
        local = local is null ? null : ServerClient.NormalizeUrl(local);
        global = global is null ? null : ServerClient.NormalizeUrl(global);
        var settings = Main.Service.Settings;
        IsConnecting = true;
        try
        {
            if (await VerifyServerAsync(local, global) is not { } verified)
                return;
            local = verified.Local;
            if (verified.Switched && string.IsNullOrWhiteSpace(RegistrationKey))
            {
                // «Ha» — yangi server: ApiKey o'chiriladi (InstallationId qoladi), holat «Ulanmagan»
                if (!await Main.RunAsync(() => Main.Service.SwitchServerAsync(local, global, verified.ServerId), Access.Settings))
                    return;
                LocalServerUrl = local ?? "";
                GlobalServerUrl = global ?? "";
                Main.Sync.Reset();
                ServerMessage = Strings.ServerSwitched;
                return;
            }
            var options = new ServerConnectionOptions { KnownServerId = verified.ServerId };
            if (string.IsNullOrWhiteSpace(RegistrationKey))
            {
                if (Main.Sync.ApiKey is not { } existing)
                {
                    ServerMessage = Main.Sync.IsKeyForeign ? Strings.ApiKeyForeignUser : Strings.RegistrationKeyRequired;
                    return;
                }
                // Manzil o'zgardi — server o'sha, kalit o'sha: tekshirib saqlaymiz (qayta ro'yxatdan o'tish shart emas)
                using (var check = new ServerConnection(local, global, existing, http: TestHttp, options: options))
                    await check.RunAsync(c => c.GetDevicesAsync());
                if (!await Main.RunAsync(() => Main.Service.SaveServerAddressesAsync(local, global), Access.Settings))
                    return; // saqlanmadi — xato holat qatorida
                if (verified.ServerId is { } learned && settings.ServerId != learned)
                    await Main.RunAsync(() => Main.Service.SaveServerIdAsync(learned), Access.Settings);
            }
            else
            {
                var name = string.IsNullOrWhiteSpace(settings.CompanyName) ? Environment.MachineName : settings.CompanyName;
                var key = RegistrationKey.Trim();
                Guid? restore = null;
                if (!string.IsNullOrWhiteSpace(RestoreInstallationId))
                {
                    if (!Guid.TryParse(RestoreInstallationId.Trim(), out var given) || given == Guid.Empty)
                    {
                        ServerMessage = Strings.RestoreInstallationIdInvalid;
                        return;
                    }
                    restore = given;
                    if (Main.Service.Employees.Count > 0 && !await Main.Dialogs.ConfirmAsync(Strings.ConfirmRestoreInstallation(given)))
                        return;
                }
                RegisterInstallationResponse res;
                using (var register = new ServerConnection(local, global, null, http: TestHttp, options: options))
                    res = await register.RunAsync(c => c.RegisterAsync(name, key, restore ?? settings.InstallationId));
                var serverId = verified.ServerId;
                var saved = restore is null
                    ? await Main.RunAsync(() => Main.Service.SaveServerConnectionAsync(local, global, SecretProtector.Protect(res.ApiKey), serverId), Access.Settings)
                    // Tiklash: JOIN muvaffaqiyatidagi oqim — o'rnatma ID almashadi, kursorlar 0 → to'liq pull (asosiy mashina: TabelBase 0)
                    : await Main.RunAsync(() => Main.Service.SaveJoinedInstallationAsync(local, global, res.InstallationId,
                        SecretProtector.Protect(res.ApiKey), 0, serverId), Access.Settings);
                if (!saved)
                    return;
                RegistrationKey = "";
                RestoreInstallationId = "";
                InstallationId = res.InstallationId.ToString();
            }
            LocalServerUrl = local ?? "";
            GlobalServerUrl = global ?? "";
            Main.Sync.Reset();
            await Main.Sync.SyncNowAsync();
            ServerMessage = Main.Sync.IsConnected ? Strings.ServerConnected : Main.Sync.LastError;
        }
        catch (ServerException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            ServerMessage = Strings.InstallationAlreadyRegistered;
        }
        catch (ServerIdentityException ex)
        {
            ServerMessage = Strings.ServerAddressForeign(ex.Url);
        }
        catch (ServerException ex) when (ex.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            ServerMessage = Strings.RegistrationKeyWrong;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerException or JsonException)
        {
            Log.Warning("Serverga ulanish: {Error}", ex.Message);
            ServerMessage = Strings.ServerUnreachable(ex.Message);
        }
        catch (Exception ex)
        {
            // #4: dastur hech qachon yopilmasin — kutilmagan xato ham shu yerda ko'rsatiladi
            Log.Error(ex, "Serverga ulanish: kutilmagan xato");
            ServerMessage = Strings.ServerUnreachable(ex.Message);
        }
        finally
        {
            IsConnecting = false;
            RefreshServer();
        }
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        await Main.Sync.SyncNowAsync();
        ServerMessage = Main.Sync.IsConnected ? null : Main.Sync.LastError;
    }

    /// <summary>
    /// B2.7: «Yangi rejimga o'tish» — faqat server v2 protokolida (health.Protocol); tasdiq (standart «Yo'q»): eski baza serverga
    /// ko'chirilganiga ishonch (import-legacy). So'ng baza yopiladi va <c>backups\pre-v2-…</c> ga ko'chadi, server.json yoziladi, dastur qayta ochiladi.
    /// </summary>
    [RelayCommand]
    private async Task SwitchToV2Async()
    {
        ServerMessage = null;
        var settings = Main.Service.Settings;
        if (!V2Switch.CanSwitch(settings) || Main.Sync.Connection is not { } connection)
        {
            ServerMessage = Main.Sync.NotConfiguredText;
            return;
        }
        HealthResponse health;
        try
        {
            health = await connection.RunAsync(c => c.HealthAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerException or ServerIdentityException or JsonException)
        {
            ServerMessage = Strings.ServerUnreachable(ex.Message);
            return;
        }
        if (health.Protocol != Oylik.Contracts.V2.ApiV2.Protocol)
        {
            ServerMessage = Strings.V2NotSupported;
            return;
        }
        if (!await Main.Dialogs.ConfirmAsync(Strings.ConfirmSwitchToV2, Strings.SwitchToV2, defaultNo: true))
            return;

        var json = V2Switch.ServerJson(settings, health.ServerId, Environment.MachineName);
        Main.Sync.Stop();
        Main.Service.Dispose();
        try
        {
            var folder = V2Switch.Apply(Main.Paths, json, DateTimeOffset.Now);
            Log.Information("v2 ga o'tildi: eski baza {Folder}", folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "v2 ga o'tish: baza ko'chmadi");
            await Main.Dialogs.MessageAsync(Strings.SwitchToV2, Strings.SwitchToV2Failed(ex.Message));
        }
        Main.Restart?.Invoke(); // muvaffaqiyat — v2 qobiq; xato — eski qobiq o'z bazasi bilan
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (!await Main.Dialogs.ConfirmAsync(Strings.ConfirmDisconnectServer))
            return;
        await Main.RunAsync(() => Main.Service.SaveServerConnectionAsync(null, null, null));
        LocalServerUrl = "";
        GlobalServerUrl = "";
        Main.Sync.Reset();
        RefreshServer();
    }

    /// <summary>6-bo'lim QR payload: {"server","installationId","code"} — 10 daqiqalik kod.</summary>
    [RelayCommand]
    private async Task ShowQrAsync()
    {
        ServerMessage = null;
        var connection = Main.Sync.Connection;
        if (connection is null)
        {
            ServerMessage = Main.Sync.NotConfiguredText;
            return;
        }
        try
        {
            var settings = Main.Service.Settings;
            var code = await connection.RunAsync(c => c.CreatePairingCodeAsync(settings.InstallationId));
            var payload = QrPayload(connection.LocalUrl, connection.GlobalUrl, settings.InstallationId, code.Code, LanAddress.Current());
            var json = JsonSerializer.Serialize(payload, Api.Json);
            await Main.Dialogs.ShowDialogAsync(new PairingQrWindow(json, payload, code.ExpiresAt));
            await Main.Sync.SyncNowAsync(); // yangi qurilma ro'yxatda ko'rinsin
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerException or JsonException)
        {
            ServerMessage = Strings.ServerUnreachable(ex.Message);
        }
    }

    /// <summary>
    /// Server — global (faqat lokal bo'lsa — lokal); LocalServer — ikkalasi bo'lsa lokal (eski telefon faqat Server'ni o'qiydi).
    /// #3: lokal xosti localhost bo'lsa — telefonga LAN IPv4 beriladi; topilmasa va global bor bo'lsa — faqat global.
    /// </summary>
    public static PairingQrPayload QrPayload(string? localUrl, string? globalUrl, Guid installationId, string code, IEnumerable<NetInterface> interfaces)
    {
        var local = localUrl is null ? null : LanAddress.ForPhone(localUrl, interfaces) ?? (globalUrl is null ? localUrl : null);
        var both = local is not null && globalUrl is not null;
        return new PairingQrPayload(globalUrl ?? local!, installationId, code, both ? local : null);
    }

    private async Task DeactivateAsync(Device device)
    {
        if (!await Main.Dialogs.ConfirmAsync(Strings.ConfirmDeactivateDevice(device.Name)))
            return;
        var connection = Main.Sync.Connection;
        if (connection is null)
            return;
        try
        {
            await connection.RunAsync(c => c.DeactivateDeviceAsync(device.Id));
            await Main.Sync.SyncNowAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerException)
        {
            ServerMessage = Strings.ServerUnreachable(ex.Message);
        }
    }
}
