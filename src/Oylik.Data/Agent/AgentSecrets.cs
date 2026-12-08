using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Oylik.Data.Agent;

/// <summary>
/// Bosqich 8 §1(a): agent sirlari — server API kaliti va terminal parollari (kalit — <see cref="TerminalConfig.Key"/>) —
/// <c>agent.secrets</c> faylida, DPAPI <b>LocalMachine</b> bilan shifrlangan (xizmat LocalSystem'da, tray foydalanuvchida —
/// ikkalasi ham o'qiy oladi; fayl faqat shu kompyuterda ochiladi). agent.json da sir turmaydi. Windows'dan tashqarida (testlar) — ochiq.
/// Har o'zgarish darhol atomar yoziladi (tmp → rename). Oqimlar uchun xavfsiz. 0.3.4: har o'zgarish faylning HOZIRGI holatiga qo'llanadi
/// (o'qi → o'zgartir → yoz) — xizmat eski nusxasini yozib, tray hozirgina saqlagan yangi server kalitini o'chirib yubormasin.
/// </summary>
public sealed class AgentSecrets
{
    public const string FileName = "agent.secrets";
    private const string Prefix = "dpapi-m:";
    private static readonly byte[] Entropy = "Oylik.AgentSecrets.v1"u8.ToArray();

    private readonly object _gate = new();
    private readonly Action<string> _log;
    private string? _serverApiKey;
    private bool _serverApiKeyUnreadable;
    private readonly Dictionary<string, string> _terminals = new(StringComparer.Ordinal);
    private bool _loaded;

    public AgentSecrets(string directory, Action<string>? log = null)
    {
        Path = System.IO.Path.Combine(directory, FileName);
        _log = log ?? (_ => { });
    }

    public string Path { get; }

    /// <summary>Server API kaliti (ochiq matn, xotirada); yo'q yoki ochib bo'lmasa — null.</summary>
    public string? ServerApiKey
    {
        get { lock (_gate) { EnsureLoaded(); return _serverApiKey; } }
    }

    /// <summary>Kalit faylda bor, lekin shu kompyuterda ochib bo'lmadi (boshqa kompyuterdan ko'chirilgan fayl).</summary>
    public bool ServerApiKeyUnreadable
    {
        get { lock (_gate) { EnsureLoaded(); return _serverApiKeyUnreadable; } }
    }

    public void SetServerApiKey(string? apiKey)
    {
        lock (_gate)
        {
            LoadLatest();
            _serverApiKey = string.IsNullOrEmpty(apiKey) ? null : apiKey;
            _serverApiKeyUnreadable = false;
            Save();
        }
    }

    public string? GetTerminalPassword(string key)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _terminals.GetValueOrDefault(key);
        }
    }

    public bool HasTerminalPassword(string key) => GetTerminalPassword(key) is { Length: > 0 };

    public IReadOnlyCollection<string> TerminalKeys
    {
        get { lock (_gate) { EnsureLoaded(); return _terminals.Keys.ToList(); } }
    }

    /// <param name="password">null/bo'sh — o'chiriladi.</param>
    public void SetTerminalPassword(string key, string? password)
    {
        lock (_gate)
        {
            LoadLatest();
            if (string.IsNullOrEmpty(password))
                _terminals.Remove(key);
            else
                _terminals[key] = password;
            Save();
        }
    }

    /// <summary>Seriya bilingach: <c>url:…</c> kalitidagi parol seriya kalitiga ko'chadi (bor bo'lsa ustidan yozilmaydi).</summary>
    public void RenameTerminal(string oldKey, string newKey)
    {
        if (oldKey == newKey)
            return;
        lock (_gate)
        {
            LoadLatest();
            if (!_terminals.Remove(oldKey, out var password))
                return;
            _terminals.TryAdd(newKey, password);
            Save();
        }
    }

    /// <summary>Faqat ro'yxatdagi kalitlar qoladi (o'chirilgan terminalning paroli faylda qolmasin).</summary>
    public void KeepOnly(IEnumerable<string> keys)
    {
        var keep = keys.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            LoadLatest();
            var removed = _terminals.Keys.Where(k => !keep.Contains(k)).ToList();
            if (removed.Count == 0)
                return;
            foreach (var k in removed)
                _terminals.Remove(k);
            Save();
        }
    }

    /// <summary>Boshqa jarayon (tray) faylni yangilagan bo'lishi mumkin — keyingi o'qishda qaytadan yuklanadi (xizmat har tick'da).</summary>
    public void Reload()
    {
        lock (_gate)
        {
            _loaded = false;
            _serverApiKey = null;
            _serverApiKeyUnreadable = false;
            _terminals.Clear();
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
            return;
        _loaded = true;
        if (Read() is { } file)
            Apply(file);
    }

    /// <summary>
    /// Yozishdan oldin: faylning hozirgi holati (boshqa jarayon — tray yoki xizmat — yozgan bo'lishi mumkin). Hozir o'qib bo'lmasa
    /// (boshqa jarayon almashtirayotgan payt, buzilgan fayl) — xotiradagi nusxa qoladi: bo'sh holat bilan ustidan yozilmaydi.
    /// </summary>
    private void LoadLatest()
    {
        var file = Read();
        if (file is not null)
            Apply(file);
        else
            EnsureLoaded();
        _loaded = true;
    }

    private sealed record FileState(string? ServerApiKey, bool ServerApiKeyUnreadable, Dictionary<string, string> Terminals);

    /// <summary>Fayl yo'q — bo'sh holat; o'qib/tahlil qilib bo'lmadi — null (log).</summary>
    private FileState? Read()
    {
        var terminals = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(Path))
            return new(null, false, terminals);
        try
        {
            if (JsonNode.Parse(File.ReadAllBytes(Path)) is not JsonObject root)
                return null;
            string? apiKey = null;
            var unreadable = false;
            if (root["server"]?["apiKey"]?.GetValue<string>() is { Length: > 0 } key)
            {
                apiKey = Unprotect(key);
                unreadable = apiKey is null;
            }
            if (root["terminals"] is JsonObject list)
                foreach (var (k, v) in list)
                    if (v?.GetValue<string>() is { Length: > 0 } stored && Unprotect(stored) is { } plain)
                        terminals[k] = plain;
            return new(apiKey, unreadable, terminals);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or FormatException or UnauthorizedAccessException)
        {
            _log($"{FileName} o'qilmadi: {ex.Message}");
            return null;
        }
    }

    private void Apply(FileState file)
    {
        _serverApiKey = file.ServerApiKey;
        _serverApiKeyUnreadable = file.ServerApiKeyUnreadable;
        _terminals.Clear();
        foreach (var (k, v) in file.Terminals)
            _terminals[k] = v;
    }

    private void Save()
    {
        var root = new JsonObject
        {
            ["server"] = new JsonObject { ["apiKey"] = _serverApiKey is null ? null : Protect(_serverApiKey) },
            ["terminals"] = new JsonObject(_terminals.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create<string, JsonNode?>(p.Key, Protect(p.Value)))),
        };
        AtomicFile.Write(Path, Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
    }

    private static string Protect(string secret)
    {
        if (!OperatingSystem.IsWindows())
            return secret;
        return Prefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.LocalMachine));
    }

    private static string? Unprotect(string stored)
    {
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
            return stored;
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[Prefix.Length..]), Entropy, DataProtectionScope.LocalMachine));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>Atomar yozish: <c>fayl.tmp</c> ga yozib, ustiga ko'chiriladi (yarim yozilgan fayl qolmaydi; kuzatuvchi bitta hodisa ko'radi).</summary>
public static class AtomicFile
{
    public static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }
}
