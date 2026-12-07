using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Oylik.Data.Agent;

/// <summary>Bitta o'qish natijasi: to'g'ri sozlama yoki xatolar (qator raqamlari bilan); faylga ochiq yozilgan parollar alohida.</summary>
/// <param name="Missing">Fayl yo'q (birinchi ishga tushish) — <see cref="Config"/> bo'sh.</param>
public sealed record AgentConfigLoad(AgentConfig? Config, IReadOnlyList<AgentConfigError> Errors, IReadOnlyDictionary<string, string> PlainPasswords, bool Missing = false)
{
    public bool Ok => Config is not null && Errors.Count == 0;
}

/// <summary>
/// Bosqich 8 §1: <c>agent.json</c> — o'qish (qator raqamli validatsiya), yozish (atomar), kuzatish (FileSystemWatcher + 1 s debounce).
/// Xato faylda — <see cref="Current"/> oxirgi to'g'ri sozlama bo'lib qoladi, <see cref="Errors"/>/<see cref="Failed"/> xabar beradi
/// («agent.json 12-qator: rejim noma'lum "kirish"»). Faylga ochiq <c>"password"</c> yozilsa — <see cref="AgentSecrets"/> ga shifrlab
/// ko'chiriladi va faylda <see cref="PasswordStored"/> qoladi. Sxema (<see cref="AgentConfigSchema"/>) fayl yoniga yoziladi — muharrirlar uchun.
/// </summary>
public sealed class AgentConfigFile : IDisposable
{
    public const string FileName = "agent.json";
    public const string SchemaFileName = "agent.schema.json";
    /// <summary>Faylda parol o'rnida turadigan belgi — parol <see cref="AgentSecrets"/> da.</summary>
    public const string PasswordStored = "<saqlangan>";
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly AgentSecrets _secrets;
    private readonly Action<string> _log;
    private AgentConfig _current = AgentConfig.Empty;
    private IReadOnlyList<AgentConfigError> _errors = [];
    private byte[]? _lastBytes;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;

    public AgentConfigFile(string directory, AgentSecrets secrets, Action<string>? log = null)
    {
        Directory = directory;
        Path = System.IO.Path.Combine(directory, FileName);
        _secrets = secrets;
        _log = log ?? (_ => { });
    }

    public string Directory { get; }
    public string Path { get; }
    public AgentSecrets Secrets => _secrets;
    public bool Exists => File.Exists(Path);

    /// <summary>Oxirgi to'g'ri sozlama (fayl yo'q/xato — bo'sh yoki avvalgi).</summary>
    public AgentConfig Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>Oxirgi o'qish xatolari (bo'sh — fayl to'g'ri).</summary>
    public IReadOnlyList<AgentConfigError> Errors
    {
        get { lock (_gate) return _errors; }
    }

    /// <summary>Tray/oyna uchun bitta qator: birinchi xato (yoki null).</summary>
    public string? ErrorText => Errors.Count == 0 ? null : Errors[0].ToString();

    /// <summary>To'g'ri sozlama o'qildi/yozildi (tashqi tahrir ham, <see cref="Save"/> ham) — fon oqimida chaqirilishi mumkin.</summary>
    public event Action<AgentConfig>? Changed;

    /// <summary>Fayl xato — oxirgi to'g'ri sozlama bilan davom etiladi; xabar log/tray uchun.</summary>
    public event Action<IReadOnlyList<AgentConfigError>>? Failed;

    /// <summary>Faylni o'qiydi, tekshiradi; ochiq parollarni sirlarga ko'chirib faylni qayta yozadi. To'g'ri bo'lsa <see cref="Current"/> yangilanadi.</summary>
    public AgentConfigLoad Load()
    {
        byte[] bytes;
        try
        {
            if (!Exists)
            {
                lock (_gate)
                {
                    _current = AgentConfig.Empty;
                    _errors = [];
                    _lastBytes = null;
                }
                return new AgentConfigLoad(AgentConfig.Empty, [], new Dictionary<string, string>(), Missing: true);
            }
            bytes = File.ReadAllBytes(Path);
        }
        catch (IOException ex)
        {
            var err = new AgentConfigError($"o'qilmadi: {ex.Message}");
            lock (_gate) _errors = [err];
            return new AgentConfigLoad(null, [err], new Dictionary<string, string>());
        }
        var load = AgentConfigParser.Parse(bytes);
        if (load.Config is { } config)
        {
            if (load.PlainPasswords.Count > 0)
            {
                foreach (var (key, password) in load.PlainPasswords)
                    _secrets.SetTerminalPassword(key, password);
                _log($"{FileName}: {load.PlainPasswords.Count} terminal paroli shifrlab saqlandi, fayldan olib tashlandi");
                bytes = AgentConfigWriter.Serialize(config, _secrets.HasTerminalPassword);
                AtomicFile.Write(Path, bytes);
            }
            lock (_gate)
            {
                _current = config;
                _errors = [];
                _lastBytes = bytes;
            }
        }
        else
        {
            lock (_gate)
            {
                _errors = load.Errors;
                _lastBytes = bytes;
            }
        }
        return load;
    }

    /// <summary>
    /// Tekshirib (xato — <see cref="AgentConfigException"/>), normallab, atomar yozadi; <see cref="Current"/> yangilanadi, <see cref="Changed"/>
    /// chaqiriladi. Parollar faylga yozilmaydi (bor bo'lsa <see cref="PasswordStored"/>); o'chirilgan terminal paroli sirlardan ham o'chadi.
    /// </summary>
    public AgentConfig Save(AgentConfig config)
    {
        var normalized = config.Normalized();
        var errors = normalized.Validate();
        if (errors.Count > 0)
            throw new AgentConfigException(errors);
        _secrets.KeepOnly(normalized.Terminals.Select(t => t.Key));
        var bytes = AgentConfigWriter.Serialize(normalized, _secrets.HasTerminalPassword);
        AtomicFile.Write(Path, bytes);
        lock (_gate)
        {
            _current = normalized;
            _errors = [];
            _lastBytes = bytes;
        }
        Changed?.Invoke(normalized);
        return normalized;
    }

    /// <summary>Sxema faylini (muharrirlar uchun) agent.json yoniga yozadi — yo'q yoki eskirgan bo'lsa.</summary>
    public void EnsureSchemaFile()
    {
        var path = System.IO.Path.Combine(Directory, SchemaFileName);
        var bytes = Encoding.UTF8.GetBytes(AgentConfigSchema.Json);
        try
        {
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                return;
            AtomicFile.Write(path, bytes);
        }
        catch (IOException ex)
        {
            _log($"{SchemaFileName} yozilmadi: {ex.Message}");
        }
    }

    /// <summary>Tashqi tahrirni kuzatish: o'zgarishdan 1 s keyin qayta o'qiladi (o'zimiz yozgan bayt-ba-bayt bir xil fayl o'tkaziladi).</summary>
    public void StartWatching()
    {
        if (_watcher is not null)
            return;
        System.IO.Directory.CreateDirectory(Directory);
        _debounce = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(Directory, FileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        _watcher.Changed += (_, _) => Touch();
        _watcher.Created += (_, _) => Touch();
        _watcher.Renamed += (_, _) => Touch();
        _watcher.Deleted += (_, _) => Touch();
        _watcher.EnableRaisingEvents = true;
    }

    private void Touch() => _debounce?.Change(Debounce, Timeout.InfiniteTimeSpan);

    private void Reload()
    {
        try
        {
            if (!Exists)
            {
                var err = new AgentConfigError("fayl topilmadi — oxirgi sozlama bilan davom etiladi");
                lock (_gate) _errors = [err];
                _log(err.ToString());
                Failed?.Invoke([err]);
                return;
            }
            var bytes = File.ReadAllBytes(Path);
            lock (_gate)
            {
                if (_lastBytes is not null && bytes.AsSpan().SequenceEqual(_lastBytes))
                    return; // o'zimiz yozdik (yoki o'zgarish yo'q)
            }
            var load = Load();
            if (load.Ok)
            {
                _log($"{FileName} o'zgardi — qayta o'qildi ({load.Config!.Terminals.Count} terminal)");
                Changed?.Invoke(load.Config!);
            }
            else
            {
                foreach (var e in load.Errors)
                    _log(e.ToString());
                Failed?.Invoke(load.Errors);
            }
        }
        catch (IOException)
        {
            Touch(); // muharrir hali yozmoqda — yana 1 s
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
        _debounce?.Dispose();
        _debounce = null;
    }
}

/// <summary>agent.json → <see cref="AgentConfig"/>; xatolar qator raqami bilan. Izohlar va oxirgi vergul ruxsat (odam tahrirlaydi).</summary>
public static class AgentConfigParser
{
    private abstract record Node(int Line);
    private sealed record ValueNode(JsonTokenType Type, string? Text, int Line) : Node(Line);
    private sealed record ObjectNode(List<(string Name, int Line, Node Value)> Props, int Line) : Node(Line);
    private sealed record ArrayNode(List<Node> Items, int Line) : Node(Line);

    public static AgentConfigLoad Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    public static AgentConfigLoad Parse(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        var data = span.ToArray();
        var newlines = new List<int>();
        for (var i = 0; i < data.Length; i++)
            if (data[i] == (byte)'\n')
                newlines.Add(i);
        int LineOf(long index)
        {
            var pos = newlines.BinarySearch((int)Math.Min(index, int.MaxValue));
            return (pos >= 0 ? pos : ~pos) + 1;
        }

        var errors = new List<AgentConfigError>();
        var plain = new Dictionary<string, string>(StringComparer.Ordinal);
        Node root;
        try
        {
            var reader = new Utf8JsonReader(data, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!reader.Read())
                return new AgentConfigLoad(null, [new AgentConfigError("fayl bo'sh", 1)], plain);
            root = ReadNode(ref reader, LineOf);
        }
        catch (JsonException ex)
        {
            var message = ex.Message;
            var cut = message.IndexOf(" LineNumber:", StringComparison.Ordinal);
            if (cut > 0)
                message = message[..cut].TrimEnd();
            return new AgentConfigLoad(null, [new AgentConfigError($"JSON xatosi — {message}", (int?)(ex.LineNumber + 1))], plain);
        }

        if (root is not ObjectNode rootObject)
            return new AgentConfigLoad(null, [new AgentConfigError("ildiz obyekt { } bo'lishi kerak", root.Line)], plain);

        var lines = new AgentConfigLines();
        string? local = null, global = null;
        var autoClockFix = false;
        var lookBack = AgentConfig.DefaultInitialLookBackDays;
        var terminals = new List<TerminalConfig>();
        foreach (var (name, nameLine, value) in rootObject.Props)
        {
            switch (name)
            {
                case "$schema":
                    break;
                case "autoClockFix":
                    if (value is ValueNode { Type: JsonTokenType.True or JsonTokenType.False } flag)
                        autoClockFix = flag.Type == JsonTokenType.True;
                    else
                        errors.Add(new("\"autoClockFix\" true yoki false bo'lishi kerak", nameLine));
                    break;
                case "initialLookBackDays":
                    lines.Set("initialLookBackDays", nameLine); // oraliq (0–30) — Validate'da, shu qator bilan
                    if (value is ValueNode { Type: JsonTokenType.Number, Text: { } days }
                        && int.TryParse(days, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n))
                        lookBack = n;
                    else
                        errors.Add(new($"\"initialLookBackDays\" butun son bo'lishi kerak (0–{AgentConfig.MaxInitialLookBackDays})", nameLine));
                    break;
                case "server":
                    if (value is not ObjectNode server)
                    {
                        errors.Add(new("\"server\" obyekt { } bo'lishi kerak", nameLine));
                        break;
                    }
                    foreach (var (sName, sLine, sValue) in server.Props)
                    {
                        if (sName is not ("local" or "global"))
                        {
                            errors.Add(new($"noma'lum maydon \"{sName}\" (local | global)", sLine));
                            continue;
                        }
                        var text = StringOrNull(sValue, sName, sLine, errors);
                        lines.Set("server." + sName, sLine);
                        if (sName == "local") local = text; else global = text;
                    }
                    break;
                case "terminals":
                    if (value is not ArrayNode array)
                    {
                        errors.Add(new("\"terminals\" ro'yxat [ ] bo'lishi kerak", nameLine));
                        break;
                    }
                    lines.Terminals = nameLine;
                    for (var i = 0; i < array.Items.Count; i++)
                    {
                        if (array.Items[i] is not ObjectNode item)
                        {
                            errors.Add(new("terminal obyekt { } bo'lishi kerak", array.Items[i].Line));
                            continue;
                        }
                        lines.Set($"terminals[{i}]", item.Line);
                        var t = new TerminalConfig();
                        foreach (var (f, fLine, fValue) in item.Props)
                        {
                            lines.Set($"terminals[{i}].{f}", fLine);
                            switch (f)
                            {
                                case "serial":
                                    t = t with { Serial = StringOrNull(fValue, f, fLine, errors) ?? "" };
                                    break;
                                case "name":
                                    t = t with { Name = StringOrNull(fValue, f, fLine, errors) ?? "" };
                                    break;
                                case "url":
                                    t = t with { Url = StringOrNull(fValue, f, fLine, errors) ?? "" };
                                    break;
                                case "mode":
                                    var code = StringOrNull(fValue, f, fLine, errors);
                                    if (code is null)
                                        break;
                                    if (TerminalModes.Parse(code) is { } mode)
                                        t = t with { Mode = mode };
                                    else
                                        errors.Add(new($"rejim noma'lum \"{code}\" ({TerminalModes.AllCodes})", fLine));
                                    break;
                                case "enabled":
                                    if (fValue is ValueNode { Type: JsonTokenType.True or JsonTokenType.False } b)
                                        t = t with { Enabled = b.Type == JsonTokenType.True };
                                    else
                                        errors.Add(new("\"enabled\" true yoki false bo'lishi kerak", fLine));
                                    break;
                                case "password":
                                    var password = StringOrNull(fValue, f, fLine, errors);
                                    if (password is { Length: > 0 } && password != AgentConfigFile.PasswordStored)
                                        plain[$"#{i}"] = password; // kalit pastda (seriya/manzil normallangach)
                                    break;
                                default:
                                    errors.Add(new($"noma'lum maydon \"{f}\" (serial | name | url | mode | enabled | password)", fLine));
                                    break;
                            }
                        }
                        terminals.Add(t);
                    }
                    break;
                default:
                    errors.Add(new($"noma'lum maydon \"{name}\" (server | terminals | autoClockFix | initialLookBackDays)", nameLine));
                    break;
            }
        }

        var config = new AgentConfig
        {
            Server = new ServerConfig(local, global), Terminals = terminals, AutoClockFix = autoClockFix, InitialLookBackDays = lookBack,
        }.Normalized();
        errors.AddRange(config.Validate(lines));
        var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
        if (errors.Count == 0)
            foreach (var (index, password) in plain)
                passwords[config.Terminals[int.Parse(index[1..], System.Globalization.CultureInfo.InvariantCulture)].Key] = password;
        return new AgentConfigLoad(errors.Count == 0 ? config : null, errors, passwords);
    }

    private static string? StringOrNull(Node node, string field, int line, List<AgentConfigError> errors)
    {
        switch (node)
        {
            case ValueNode { Type: JsonTokenType.String } s:
                return string.IsNullOrWhiteSpace(s.Text) ? null : s.Text.Trim();
            case ValueNode { Type: JsonTokenType.Null }:
                return null;
            default:
                errors.Add(new($"\"{field}\" matn bo'lishi kerak", line));
                return null;
        }
    }

    private static Node ReadNode(ref Utf8JsonReader r, Func<long, int> lineOf)
    {
        var line = lineOf(r.TokenStartIndex);
        switch (r.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                var props = new List<(string, int, Node)>();
                while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                {
                    var name = r.GetString()!;
                    var nameLine = lineOf(r.TokenStartIndex);
                    r.Read();
                    props.Add((name, nameLine, ReadNode(ref r, lineOf)));
                }
                return new ObjectNode(props, line);
            }
            case JsonTokenType.StartArray:
            {
                var items = new List<Node>();
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    items.Add(ReadNode(ref r, lineOf));
                return new ArrayNode(items, line);
            }
            case JsonTokenType.String:
                return new ValueNode(JsonTokenType.String, r.GetString(), line);
            case JsonTokenType.Number:
                return new ValueNode(JsonTokenType.Number, Encoding.UTF8.GetString(r.HasValueSequence ? System.Buffers.BuffersExtensions.ToArray(r.ValueSequence) : r.ValueSpan.ToArray()), line);
            default:
                return new ValueNode(r.TokenType, null, line);
        }
    }
}

/// <summary>agent.json yozuvi — odam o'qiydigan tartib (serial, name, url, mode, enabled, password), kirill ismlar ochiq (escape'siz).</summary>
public static class AgentConfigWriter
{
    public static byte[] Serialize(AgentConfig config, Func<string, bool> hasPassword)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("$schema", "./" + AgentConfigFile.SchemaFileName);
            w.WritePropertyName("server");
            w.WriteStartObject();
            w.WriteString("local", config.Server.LocalUrl);
            w.WriteString("global", config.Server.GlobalUrl);
            w.WriteEndObject();
            w.WriteBoolean("autoClockFix", config.AutoClockFix);
            w.WriteNumber("initialLookBackDays", config.InitialLookBackDays);
            w.WritePropertyName("terminals");
            w.WriteStartArray();
            foreach (var t in config.Terminals)
            {
                w.WriteStartObject();
                w.WriteString("serial", t.Serial);
                w.WriteString("name", t.Name);
                w.WriteString("url", t.Url);
                w.WriteString("mode", TerminalModes.Code(t.Mode));
                w.WriteBoolean("enabled", t.Enabled);
                if (hasPassword(t.Key))
                    w.WriteString("password", AgentConfigFile.PasswordStored);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }
}
