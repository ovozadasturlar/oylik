using Oylik.Data.Sync;
using Oylik.Data.Terminal;

namespace Oylik.Data.Agent;

/// <summary>
/// Bosqich 8 §1: terminal rejimi — agent.json `mode` qiymati. Hozircha (server qarori Contracts'dan keyin) agent o'zi qo'llaydi:
/// Button — terminal ekranida Kelish/Ketish tugmasi, tur xodim bosgan tugmadan; Auto — tugmasiz, almashinuv (oxirgi holatga qarab);
/// In/Out — tugmasiz, har tanish Keldi / Ketdi.
/// </summary>
public enum TerminalMode
{
    Button,
    Auto,
    In,
    Out,
}

public static class TerminalModes
{
    public const string Button = "button";
    public const string Auto = "auto";
    public const string In = "in";
    public const string Out = "out";

    public static readonly IReadOnlyList<TerminalMode> All = [TerminalMode.Button, TerminalMode.Auto, TerminalMode.In, TerminalMode.Out];

    /// <summary>Fayl qiymati: <c>button | auto | in | out</c>.</summary>
    public static string Code(TerminalMode mode) => mode switch
    {
        TerminalMode.Button => Button,
        TerminalMode.Auto => Auto,
        TerminalMode.In => In,
        TerminalMode.Out => Out,
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>Katta-kichik harf farqsiz; noma'lum — null.</summary>
    public static TerminalMode? Parse(string? code) => code?.Trim().ToLowerInvariant() switch
    {
        Button => TerminalMode.Button,
        Auto => TerminalMode.Auto,
        In => TerminalMode.In,
        Out => TerminalMode.Out,
        _ => null,
    };

    /// <summary>Barcha kodlar — xato xabari uchun («button | auto | in | out»).</summary>
    public static string AllCodes => string.Join(" | ", All.Select(Code));
}

/// <summary>
/// agent.json dagi bitta terminal. Kalit — <see cref="Serial"/> (IP almashadi); seriya hali bilinmasa (terminal birinchi
/// ulanishgacha) sirlar/kursorlar manzil bo'yicha (<see cref="Key"/>) saqlanadi va seriya bilingach ko'chiriladi.
/// Parol bu yerda YO'Q — <see cref="AgentSecrets"/> (DPAPI).
/// </summary>
public sealed record TerminalConfig
{
    public string Serial { get; init; } = "";

    /// <summary>Eshik nomi («Asosiy», «Garaj») — ≤ <see cref="AgentConfig.MaxNameLength"/>, agent ichida takrorlanmas; bo'sh → «Terminal N».</summary>
    public string Name { get; init; } = "";

    /// <summary>Normallangan (<see cref="HikTerminalClient.NormalizeUrl"/>: http:// qo'shilgan, oxirida / yo'q).</summary>
    public string Url { get; init; } = "";

    public TerminalMode Mode { get; init; } = TerminalMode.Button;

    public bool Enabled { get; init; } = true;

    /// <summary>Terminal ekranida Kelish/Ketish tugmalari (ISAPI attendanceMode manual) — faqat <see cref="TerminalMode.Button"/>.</summary>
    public bool RequireConfirm => Mode == TerminalMode.Button;

    /// <summary>Sirlar va kursorlar kaliti: seriya; bilinmasa — <c>url:{manzil}</c>.</summary>
    public string Key => KeyOf(Serial, Url);

    public static string KeyOf(string serial, string url) =>
        serial.Length > 0 ? serial : "url:" + (url.Length > 0 ? HikTerminalClient.NormalizeUrl(url) : "");

    public static string DefaultName(int number) => $"Terminal {number}";
}

/// <summary>Server manzillari (lokal — asosiy, global — zaxira); ikkalasi ham bo'lmasa server sozlanmagan.</summary>
public sealed record ServerConfig(string? LocalUrl = null, string? GlobalUrl = null)
{
    public bool HasUrl => LocalUrl is { Length: > 0 } || GlobalUrl is { Length: > 0 };
}

/// <summary>
/// Bosqich 8 §1: agentning yagona sozlama manbai — <c>agent.json</c> (odam/AI ham tahrirlaydi, UI ham shu faylga yozadi).
/// Sirlar — <see cref="AgentSecrets"/>, holat/kesh/kursorlar — agent.db (<see cref="AgentStore"/>). O'zgarmas; yangi nusxa
/// <see cref="WithTerminal"/>/<see cref="WithoutTerminal"/>/<see cref="WithServer"/> bilan, yozish — <see cref="AgentConfigFile.Save"/>.
/// </summary>
public sealed record AgentConfig
{
    public const int MaxTerminals = 10;
    public const int MaxNameLength = 40;

    /// <summary>B4 (G2): «Dastlabki import: N kun» standarti va chegarasi (agent.json <c>initialLookBackDays</c>, 0–30).</summary>
    public const int DefaultInitialLookBackDays = 30;
    public const int MaxInitialLookBackDays = 30;

    public static readonly AgentConfig Empty = new();

    public ServerConfig Server { get; init; } = new();

    public IReadOnlyList<TerminalConfig> Terminals { get; init; } = [];

    /// <summary>§2.7: terminal soati agent soatidan ±2 daqiqadan ko'p farq qilsa agent o'zi tuzatadi (kuniga bir marta, log). Standart — faqat ogohlantirish.</summary>
    public bool AutoClockFix { get; init; }

    /// <summary>
    /// B4 (G2): kursori yo'q terminal (yangi terminal yoki agent.db yangidan yaratilgan) uchun terminal tarixidan necha kun orqaga
    /// o'qiladi (0–30, standart 30); 0 — faqat hozirdan (kursor terminalning joriy oxirgi SerialNo'siga). agent.json da — baza
    /// yo'qolsa ham qoladi; o'zgarsa keyingi tick'dan (hot reload).
    /// </summary>
    public int InitialLookBackDays { get; init; } = DefaultInitialLookBackDays;

    /// <summary>Bu bosqichda agent faqat BIRINCHI yoqilgan terminal bilan ishlaydi (ko'p terminal oqimi Contracts'dan keyin).</summary>
    public TerminalConfig? ActiveTerminal => Terminals.FirstOrDefault(t => t.Enabled);

    /// <summary>Yoqilgan, lekin hali ishlatilmayotgan terminallar — holatda «kutilmoqda».</summary>
    public IReadOnlyList<TerminalConfig> WaitingTerminals => Terminals.Where(t => t.Enabled).Skip(1).ToList();

    public TerminalConfig? FindByKey(string key) => Terminals.FirstOrDefault(t => t.Key == key);

    public AgentConfig WithServer(string? localUrl, string? globalUrl) => this with { Server = new ServerConfig(localUrl, globalUrl) };

    public AgentConfig WithAutoClockFix(bool enabled) => this with { AutoClockFix = enabled };

    public AgentConfig WithInitialLookBackDays(int days) => this with { InitialLookBackDays = days };

    /// <summary>Kalit bo'yicha yangilaydi (o'rnida), yo'q bo'lsa oxiriga qo'shadi. <paramref name="replaceKey"/> — tahrirda eski kalit (seriya/manzil o'zgarsa).</summary>
    public AgentConfig WithTerminal(TerminalConfig terminal, string? replaceKey = null)
    {
        var key = replaceKey ?? terminal.Key;
        var list = Terminals.ToList();
        var index = list.FindIndex(t => t.Key == key);
        if (index >= 0)
            list[index] = terminal;
        else
            list.Add(terminal);
        return this with { Terminals = list };
    }

    public AgentConfig WithoutTerminal(string key) => this with { Terminals = Terminals.Where(t => t.Key != key).ToList() };

    /// <summary>Bo'sh nomlarga «Terminal N» (tartib bo'yicha; qo'lda berilgan nom ustidan yozilmaydi), manzillar normallanadi.</summary>
    public AgentConfig Normalized()
    {
        var used = new HashSet<string>(Terminals.Select(t => t.Name.Trim()).Where(n => n.Length > 0), StringComparer.OrdinalIgnoreCase);
        var list = new List<TerminalConfig>(Terminals.Count);
        var number = 0;
        foreach (var t in Terminals)
        {
            var name = t.Name.Trim();
            if (name.Length == 0)
            {
                do name = TerminalConfig.DefaultName(++number);
                while (used.Contains(name));
                used.Add(name);
            }
            list.Add(t with
            {
                Serial = t.Serial.Trim(),
                Name = name,
                Url = t.Url.Trim().Length > 0 ? HikTerminalClient.NormalizeUrl(t.Url) : "",
            });
        }
        static string? Url(string? u) => string.IsNullOrWhiteSpace(u) ? null : ServerClient.NormalizeUrl(u);
        return this with { Terminals = list, Server = new ServerConfig(Url(Server.LocalUrl), Url(Server.GlobalUrl)) };
    }

    /// <summary>
    /// Qoidalar (sxema bilan bir xil): server manzillari http/https; terminal ≤ 10 ta, manzil kerak (http/https), nom ≤ 40, seriya/nom/manzil
    /// takrorlanmaydi. Qator raqamlari — fayldan o'qilganda (<paramref name="lines"/>); UI'dan — null.
    /// </summary>
    public List<AgentConfigError> Validate(AgentConfigLines? lines = null)
    {
        var errors = new List<AgentConfigError>();
        void Add(string message, int? line) => errors.Add(new AgentConfigError(message, line));

        foreach (var (url, field) in new[] { (Server.LocalUrl, "local"), (Server.GlobalUrl, "global") })
            if (url is { Length: > 0 } && !ServerClient.IsValidUrl(url))
                Add($"server manzili noto'g'ri \"{url}\" (http/https)", lines?.Server(field));

        if (InitialLookBackDays is < 0 or > MaxInitialLookBackDays)
            Add($"\"initialLookBackDays\" 0–{MaxInitialLookBackDays} oralig'ida bo'lishi kerak ({InitialLookBackDays})", lines?.Root("initialLookBackDays"));

        if (Terminals.Count > MaxTerminals)
            Add($"terminallar {MaxTerminals} tadan ko'p ({Terminals.Count})", lines?.Terminals);

        var serials = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var urls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Terminals.Count; i++)
        {
            var t = Terminals[i];
            int? at(string field) => lines?.Terminal(i, field) ?? lines?.Terminal(i, null);
            if (t.Url.Length == 0)
                Add("terminal manzili (\"url\") kiritilmagan", at("url"));
            else if (!HikTerminalClient.IsValidUrl(t.Url))
                Add($"terminal manzili noto'g'ri \"{t.Url}\" (http/https)", at("url"));
            else if (!urls.TryAdd(HikTerminalClient.NormalizeUrl(t.Url), i))
                Add($"takroriy terminal manzili \"{t.Url}\"", at("url"));
            if (t.Name.Length > MaxNameLength)
                Add($"terminal nomi {MaxNameLength} belgidan uzun ({t.Name.Length})", at("name"));
            else if (t.Name.Length > 0 && !names.TryAdd(t.Name, i))
                Add($"takroriy terminal nomi \"{t.Name}\"", at("name"));
            if (t.Serial.Length > 0 && !serials.TryAdd(t.Serial, i))
                Add($"takroriy seriya \"{t.Serial}\"", at("serial"));
        }
        return errors;
    }
}

/// <summary>agent.json xatosi: qator bilan («agent.json 12-qator: …») yoki umumiy.</summary>
public sealed record AgentConfigError(string Message, int? Line = null)
{
    public override string ToString() => Line is { } l ? $"{AgentConfigFile.FileName} {l}-qator: {Message}" : $"{AgentConfigFile.FileName}: {Message}";
}

/// <summary>Fayldan o'qilgan maydonlarning qator raqamlari — xato xabari uchun.</summary>
public sealed class AgentConfigLines
{
    private readonly Dictionary<string, int> _lines = [];

    public int? Terminals { get; set; }

    public void Set(string path, int line) => _lines[path] = line;

    public int? Server(string field) => _lines.TryGetValue("server." + field, out var l) ? l : null;

    /// <summary>Ildiz maydoni (<c>initialLookBackDays</c>, …).</summary>
    public int? Root(string field) => _lines.TryGetValue(field, out var l) ? l : null;

    /// <param name="field">null — terminal obyektining o'zi.</param>
    public int? Terminal(int index, string? field) => _lines.TryGetValue(field is null ? $"terminals[{index}]" : $"terminals[{index}].{field}", out var l) ? l : null;
}

public sealed class AgentConfigException(IReadOnlyList<AgentConfigError> errors)
    : Exception(string.Join("; ", errors.Select(e => e.ToString())))
{
    public IReadOnlyList<AgentConfigError> Errors { get; } = errors;
}
