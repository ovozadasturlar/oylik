using System.Text.Json;
using Oylik.Contracts;

namespace Oylik.Client;

/// <summary>
/// v2 desktop AppData (B2): faqat <c>server.json</c> (manzillar, kalit — DPAPI), <c>ui.json</c> (til, mavzu, filtr, oxirgi login)
/// va <c>logs</c>. Baza, kesh, zaxira — yo'q (foydalanuvchi talabi). <c>OYLIK_HOME</c> — <c>%LOCALAPPDATA%\Oylik</c> o'rniga.
/// </summary>
public sealed record ClientHome(string Root)
{
    public static ClientHome Default { get; } = new(
        Environment.GetEnvironmentVariable("OYLIK_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Oylik"));

    public string ServerFile => Path.Combine(Root, "server.json");
    public string UiFile => Path.Combine(Root, "ui.json");
    public string Logs => Path.Combine(Root, "logs");

    /// <summary>v2 qobiq: <c>server.json</c> bor. Yo'q — eski (lokal baza) qobiq B2.8 gacha.</summary>
    public bool IsV2 => File.Exists(ServerFile);

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Logs);
    }

    internal static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Api.Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Atomik: vaqtinchalik fayl → almashtirish (yarim yozilgan fayl qolmaydi).</summary>
    internal static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Api.Json));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>
/// <c>server.json</c>: 6.1 ikki manzil (lokal + global), o'rnatma kaliti (DPAPI — faylda ochiq matn yo'q), o'rnatma va server ID.
/// Parol/sessiya tokeni yozilmaydi (sessiya — faqat xotirada).
/// </summary>
public sealed record ServerSettings(
    string? LocalUrl,
    string? GlobalUrl,
    string ProtectedApiKey,
    Guid InstallationId,
    Guid? ServerId = null,
    string? DeviceName = null)
{
    /// <summary>Ochiq kalit — faqat xotirada; faylga yozilmaydi.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ApiKey => SecretProtector.Unprotect(ProtectedApiKey);

    public static ServerSettings Create(string? localUrl, string? globalUrl, string apiKey, Guid installationId,
        Guid? serverId = null, string? deviceName = null) =>
        new(localUrl, globalUrl, SecretProtector.Protect(apiKey), installationId, serverId, deviceName);

    public static ServerSettings? Read(ClientHome home) => ClientHome.ReadJson<ServerSettings>(home.ServerFile);

    public void Write(ClientHome home) => ClientHome.WriteJson(home.ServerFile, this);
}

/// <summary><c>ui.json</c>: interfeys afzalliklari (ma'lumot emas).</summary>
public sealed record UiSettings(string Language = "uz-Latn", Oylik.Core.Domain.UiTheme Theme = Oylik.Core.Domain.UiTheme.Light,
    string? BranchFilter = null, string? LastLogin = null)
{
    public static UiSettings Read(ClientHome home) => ClientHome.ReadJson<UiSettings>(home.UiFile) ?? new();

    public void Write(ClientHome home) => ClientHome.WriteJson(home.UiFile, this);
}
