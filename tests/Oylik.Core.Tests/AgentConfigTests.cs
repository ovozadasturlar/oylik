using System.Text;
using Oylik.Data.Agent;

namespace Oylik.Core.Tests;

/// <summary>
/// Bosqich 8 §1: agent.json — yagona sozlama manbai. O'qish (standart qiymatlar, qator raqamli xatolar), ochiq parolni sirlarga
/// ko'chirish, atomar yozish, tashqi tahrirni kuzatish (1 s debounce), agent.secrets, sxema hujjati bilan bir xilligi.
/// </summary>
public sealed class AgentConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oylik-agent-config-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];
    private readonly AgentSecrets _secrets;
    private readonly AgentConfigFile _file;

    public AgentConfigTests()
    {
        Directory.CreateDirectory(_dir);
        _secrets = new AgentSecrets(_dir, _log.Add);
        _file = new AgentConfigFile(_dir, _secrets, _log.Add);
    }

    public void Dispose()
    {
        _file.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private void WriteFile(string json) => File.WriteAllText(_file.Path, json, new UTF8Encoding(false));

    private static string Text(params string[] lines) => string.Join("\n", lines);

    [Fact]
    public void Initial_look_back_days_is_an_integer_from_0_to_30()
    {
        // B4 (G2): agent.json initialLookBackDays — ixtiyoriy (standart 30), butun son 0–30; xato qator raqami bilan.
        AgentConfigParser.Parse("{ }").Config!.InitialLookBackDays.Should().Be(30, "standart");
        AgentConfigParser.Parse("{ \"initialLookBackDays\": 0 }").Config!.InitialLookBackDays.Should().Be(0);
        AgentConfigParser.Parse("{\n  \"initialLookBackDays\": 31\n}").Errors.Should().ContainSingle().Which.ToString()
            .Should().Be("agent.json 2-qator: \"initialLookBackDays\" 0–30 oralig'ida bo'lishi kerak (31)");
        AgentConfigParser.Parse("{ \"initialLookBackDays\": -1 }").Errors.Should().ContainSingle();
        AgentConfigParser.Parse("{ \"initialLookBackDays\": 7.5 }").Errors.Should().ContainSingle().Which.ToString()
            .Should().Be("agent.json 1-qator: \"initialLookBackDays\" butun son bo'lishi kerak (0–30)");
        AgentConfigParser.Parse("{ \"initialLookBackDays\": \"7\" }").Errors.Should().ContainSingle();
        AgentConfig.Empty.WithInitialLookBackDays(40).Validate().Should().ContainSingle("UI yo'li ham tekshiradi");
        var text = System.Text.Encoding.UTF8.GetString(AgentConfigWriter.Serialize(AgentConfig.Empty.WithInitialLookBackDays(5), _ => false));
        text.Should().Contain("\"initialLookBackDays\": 5");
        AgentConfigParser.Parse(text).Config!.InitialLookBackDays.Should().Be(5, "yozib-o'qish bir xil");
    }

    [Fact]
    public void Parses_terminals_with_defaults_and_normalizes_urls()
    {
        var load = AgentConfigParser.Parse(Text(
            "{",
            "  // izoh ruxsat (odam tahrirlaydi)",
            "  \"server\": { \"local\": \"192.168.1.10:5000/\", \"global\": null },",
            "  \"terminals\": [",
            "    { \"url\": \"192.168.1.2\" },",
            "    { \"serial\": \"DS-0002\", \"name\": \"Garaj\", \"url\": \"http://192.168.1.3/\", \"mode\": \"IN\", \"enabled\": false },",
            "  ],",
            "}"));
        load.Ok.Should().BeTrue(string.Join("; ", load.Errors));
        var c = load.Config!;
        c.Server.LocalUrl.Should().Be("http://192.168.1.10:5000");
        c.Server.GlobalUrl.Should().BeNull();
        c.Terminals.Should().HaveCount(2);
        c.Terminals[0].Should().BeEquivalentTo(new TerminalConfig { Serial = "", Name = "Terminal 1", Url = "http://192.168.1.2", Mode = TerminalMode.Button, Enabled = true });
        c.Terminals[0].Key.Should().Be("url:http://192.168.1.2", "seriya bilinmaguncha kalit — manzil");
        c.Terminals[0].RequireConfirm.Should().BeTrue();
        c.Terminals[1].Should().BeEquivalentTo(new TerminalConfig { Serial = "DS-0002", Name = "Garaj", Url = "http://192.168.1.3", Mode = TerminalMode.In, Enabled = false });
        c.Terminals[1].Key.Should().Be("DS-0002");
        c.ActiveTerminal.Should().Be(c.Terminals[0], "birinchi yoqilgan");
        c.WaitingTerminals.Should().BeEmpty();
        c.AutoClockFix.Should().BeFalse("standart — faqat ogohlantirish");

        AgentConfigParser.Parse("{ \"autoClockFix\": true, \"terminals\": [] }").Config!.AutoClockFix.Should().BeTrue();
        AgentConfigParser.Parse("{ \"autoClockFix\": \"ha\" }").Errors.Should().ContainSingle().Which.ToString().Should().Be("agent.json 1-qator: \"autoClockFix\" true yoki false bo'lishi kerak");
        var text = System.Text.Encoding.UTF8.GetString(AgentConfigWriter.Serialize(AgentConfig.Empty.WithAutoClockFix(true), _ => false));
        text.Should().Contain("\"autoClockFix\": true");
        AgentConfigParser.Parse(text).Config!.AutoClockFix.Should().BeTrue("yozib-o'qish bir xil");
    }

    [Fact]
    public void Errors_carry_line_numbers_and_file_is_rejected_as_a_whole()
    {
        var load = AgentConfigParser.Parse(Text(
            "{",                                                              // 1
            "  \"server\": { \"local\": \"ftp://x\", \"lokal\": \"a\" },",   // 2
            "  \"terminals\": [",                                             // 3
            "    {",                                                          // 4
            "      \"serial\": \"S1\",",                                      // 5
            "      \"name\": \"Asosiy\",",                                    // 6
            "      \"url\": \"192.168.1.2\",",                                // 7
            "      \"mode\": \"kirish\",",                                    // 8
            "      \"enable\": true",                                         // 9
            "    },",                                                         // 10
            "    { \"serial\": \"s1\", \"name\": \"asosiy\", \"url\": \"192.168.1.2\" },", // 11
            "    { \"name\": \"" + new string('x', 41) + "\", \"url\": \"\" },",          // 12
            "    { \"url\": \"192.168.1.5\", \"enabled\": \"ha\" }",         // 13
            "  ]",
            "}"));
        load.Ok.Should().BeFalse();
        load.Config.Should().BeNull("xato fayl butunlay rad etiladi — oxirgi to'g'ri sozlama ishlaydi");
        var texts = load.Errors.Select(e => e.ToString()).ToList();
        texts.Should().Contain("agent.json 2-qator: server manzili noto'g'ri \"ftp://x\" (http/https)");
        texts.Should().Contain("agent.json 2-qator: noma'lum maydon \"lokal\" (local | global)");
        texts.Should().Contain("agent.json 8-qator: rejim noma'lum \"kirish\" (button | auto | in | out)");
        texts.Should().Contain(t => t.StartsWith("agent.json 9-qator: noma'lum maydon \"enable\""));
        texts.Should().Contain("agent.json 11-qator: takroriy seriya \"s1\"");
        texts.Should().Contain("agent.json 11-qator: takroriy terminal nomi \"asosiy\"");
        texts.Should().Contain("agent.json 11-qator: takroriy terminal manzili \"http://192.168.1.2\"");
        texts.Should().Contain("agent.json 12-qator: terminal nomi 40 belgidan uzun (41)");
        texts.Should().Contain("agent.json 12-qator: terminal manzili (\"url\") kiritilmagan");
        texts.Should().Contain("agent.json 13-qator: \"enabled\" true yoki false bo'lishi kerak");
    }

    [Fact]
    public void Syntax_error_reports_line_and_too_many_terminals_is_rejected()
    {
        var broken = AgentConfigParser.Parse(Text("{", "  \"server\": {", "    \"local\": \"http://a\"", "  \"terminals\": []", "}"));
        broken.Ok.Should().BeFalse();
        broken.Errors.Should().ContainSingle().Which.Line.Should().Be(4, "vergul yo'q — 4-qatorda kutilmagan belgi");
        broken.Errors[0].ToString().Should().StartWith("agent.json 4-qator: JSON xatosi — ");

        var many = string.Join(",", Enumerable.Range(1, 11).Select(i => $"{{ \"url\": \"192.168.1.{i}\" }}"));
        var tooMany = AgentConfigParser.Parse($"{{ \"terminals\": [ {many} ] }}");
        tooMany.Errors.Should().ContainSingle().Which.ToString().Should().Be("agent.json 1-qator: terminallar 10 tadan ko'p (11)");

        AgentConfigParser.Parse("[]").Errors.Should().ContainSingle().Which.Message.Should().Contain("ildiz obyekt");
        AgentConfigParser.Parse("").Errors.Should().ContainSingle();
    }

    [Fact]
    public void Plain_password_in_file_is_moved_to_secrets_and_replaced_with_placeholder()
    {
        WriteFile(Text("{", "  \"terminals\": [",
            "    { \"serial\": \"S1\", \"name\": \"Asosiy\", \"url\": \"192.168.1.2\", \"password\": \"maxfiy1\" },",
            "    { \"url\": \"192.168.1.3\", \"password\": \"maxfiy2\" }",
            "  ]", "}"));
        var load = _file.Load();
        load.Ok.Should().BeTrue(string.Join("; ", load.Errors));
        load.PlainPasswords.Should().BeEquivalentTo(new Dictionary<string, string> { ["S1"] = "maxfiy1", ["url:http://192.168.1.3"] = "maxfiy2" });
        _secrets.GetTerminalPassword("S1").Should().Be("maxfiy1");
        _secrets.GetTerminalPassword("url:http://192.168.1.3").Should().Be("maxfiy2");

        var rewritten = File.ReadAllText(_file.Path);
        rewritten.Should().NotContain("maxfiy", "fayldan olib tashlandi");
        rewritten.Should().Contain("\"password\": \"<saqlangan>\"");
        rewritten.Should().Contain("\"$schema\": \"./agent.schema.json\"");
        rewritten.Should().Contain("\"name\": \"Terminal 1\"", "bo'sh nomga standart yoziladi");
        File.Exists(_file.Path + ".tmp").Should().BeFalse("atomar: tmp qolmaydi");
        _log.Should().ContainSingle(l => l.Contains("2 terminal paroli shifrlab saqlandi"));

        // Qayta o'qish — ko'chirish yo'q, sozlama o'sha.
        var again = _file.Load();
        again.Ok.Should().BeTrue();
        again.PlainPasswords.Should().BeEmpty();
        again.Config.Should().BeEquivalentTo(load.Config);
        if (OperatingSystem.IsWindows())
            File.ReadAllText(_secrets.Path).Should().NotContain("maxfiy").And.Contain("dpapi-m:", "DPAPI LocalMachine");
    }

    [Fact]
    public void Save_validates_normalizes_and_roundtrips()
    {
        var config = new AgentConfig
        {
            Server = new ServerConfig("192.168.1.10:5000", "oylik.example.uz"),
            Terminals =
            [
                new TerminalConfig { Serial = "S1", Name = "Asosiy", Url = "192.168.1.2", Mode = TerminalMode.Button },
                new TerminalConfig { Url = "192.168.1.3", Mode = TerminalMode.Out, Enabled = false },
            ],
        };
        _secrets.SetTerminalPassword("S1", "p1");
        _secrets.SetTerminalPassword("eski-terminal", "p9");
        var changed = 0;
        _file.Changed += _ => changed++;

        var saved = _file.Save(config);
        changed.Should().Be(1);
        saved.Server.Should().Be(new ServerConfig("http://192.168.1.10:5000", "http://oylik.example.uz"));
        saved.Terminals[1].Name.Should().Be("Terminal 1", "bo'sh nom — standart (qo'lda berilgan «Asosiy» tegilmaydi)");
        _file.Current.Should().Be(saved);
        _secrets.HasTerminalPassword("eski-terminal").Should().BeFalse("ro'yxatda yo'q terminal paroli sirlardan o'chadi");
        _secrets.HasTerminalPassword("S1").Should().BeTrue();

        var text = File.ReadAllText(_file.Path);
        text.Should().Contain("\"mode\": \"out\"").And.Contain("\"enabled\": false").And.Contain("\"password\": \"<saqlangan>\"");
        text.Split("<saqlangan>").Should().HaveCount(2, "faqat paroli bor terminalda");
        var reloaded = new AgentConfigFile(_dir, _secrets).Load();
        reloaded.Ok.Should().BeTrue();
        reloaded.Config.Should().BeEquivalentTo(saved);

        // Xato sozlama yozilmaydi.
        var bad = config with { Terminals = [new TerminalConfig { Url = "192.168.1.2" }, new TerminalConfig { Url = "192.168.1.2" }] };
        var act = () => _file.Save(bad);
        act.Should().Throw<AgentConfigException>().Which.Errors.Should().ContainSingle().Which.Message.Should().Contain("takroriy terminal manzili");
        _file.Current.Should().Be(saved);
    }

    [Fact]
    public void With_helpers_edit_the_list_by_key()
    {
        var c = AgentConfig.Empty
            .WithServer("http://a", null)
            .WithTerminal(new TerminalConfig { Url = "192.168.1.2", Name = "A" })
            .WithTerminal(new TerminalConfig { Url = "192.168.1.3", Name = "B", Enabled = false });
        c.Terminals.Should().HaveCount(2);
        c.ActiveTerminal!.Name.Should().Be("A");
        // Seriya bilingach — eski (manzil) kalit o'rnida yangilanadi, tartib saqlanadi.
        c = c.WithTerminal(new TerminalConfig { Serial = "S1", Url = "192.168.1.2", Name = "A" }, replaceKey: "url:http://192.168.1.2");
        c.Terminals.Should().HaveCount(2);
        c.Terminals[0].Serial.Should().Be("S1");
        c.FindByKey("S1").Should().NotBeNull();
        c = c.WithoutTerminal("S1");
        c.Terminals.Should().ContainSingle().Which.Name.Should().Be("B");
        c.ActiveTerminal.Should().BeNull("yagona terminal o'chiq");
    }

    [Fact]
    public async Task External_edit_is_picked_up_after_debounce_and_bad_edit_keeps_last_good_config()
    {
        _file.Save(AgentConfig.Empty.WithTerminal(new TerminalConfig { Serial = "S1", Name = "Asosiy", Url = "192.168.1.2" }));
        var changed = new TaskCompletionSource<AgentConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource<IReadOnlyList<AgentConfigError>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _file.Changed += c => changed.TrySetResult(c);
        _file.Failed += e => failed.TrySetResult(e);
        _file.StartWatching();

        // Odam/AI faylni tahrirladi: rejim o'zgardi, ikkinchi terminal qo'shildi.
        WriteFile(Text("{", "  \"terminals\": [",
            "    { \"serial\": \"S1\", \"name\": \"Asosiy\", \"url\": \"192.168.1.2\", \"mode\": \"auto\" },",
            "    { \"name\": \"Garaj\", \"url\": \"192.168.1.3\", \"mode\": \"in\" }",
            "  ]", "}"));
        var reloaded = await changed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        reloaded.Terminals.Should().HaveCount(2);
        reloaded.Terminals[0].Mode.Should().Be(TerminalMode.Auto);
        _file.Current.Should().Be(reloaded);
        _file.Errors.Should().BeEmpty();

        // Xato tahrir: oxirgi to'g'ri sozlama qoladi, xabar qator bilan.
        WriteFile(Text("{", "  \"terminals\": [", "    { \"url\": \"192.168.1.2\", \"mode\": \"kirish\" }", "  ]", "}"));
        var errors = await failed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        errors.Should().ContainSingle().Which.ToString().Should().Be("agent.json 3-qator: rejim noma'lum \"kirish\" (button | auto | in | out)");
        _file.Current.Should().Be(reloaded, "oxirgi to'g'ri sozlama bilan davom etiladi");
        _file.ErrorText.Should().StartWith("agent.json 3-qator:");
        _log.Should().Contain(l => l.StartsWith("agent.json 3-qator:"));
    }

    [Fact]
    public void Secrets_roundtrip_rename_and_unreadable_marker()
    {
        _secrets.ServerApiKey.Should().BeNull();
        _secrets.SetServerApiKey("key-1");
        _secrets.SetTerminalPassword("url:http://192.168.1.2", "pass");
        var again = new AgentSecrets(_dir);
        again.ServerApiKey.Should().Be("key-1");
        again.GetTerminalPassword("url:http://192.168.1.2").Should().Be("pass");
        again.ServerApiKeyUnreadable.Should().BeFalse();

        // Seriya bilingach kalit ko'chadi; bo'sh parol — o'chirish.
        again.RenameTerminal("url:http://192.168.1.2", "S1");
        again.GetTerminalPassword("S1").Should().Be("pass");
        again.HasTerminalPassword("url:http://192.168.1.2").Should().BeFalse();
        again.SetTerminalPassword("S1", null);
        again.TerminalKeys.Should().BeEmpty();
        again.SetServerApiKey(null);
        new AgentSecrets(_dir).ServerApiKey.Should().BeNull();

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(_secrets.Path, "{ \"server\": { \"apiKey\": \"dpapi-m:AAAA\" }, \"terminals\": {} }");
            var broken = new AgentSecrets(_dir);
            broken.ServerApiKey.Should().BeNull();
            broken.ServerApiKeyUnreadable.Should().BeTrue("boshqa kompyuterdan ko'chirilgan fayl");
        }
    }

    /// <summary>
    /// 0.3.4 (A4 tekshiruvida topildi): xizmat va tray — ikki jarayon, har biri o'z nusxasi bilan. Tray JOIN'da yangi kalitni saqlagach
    /// xizmatning keyingi yozuvi (seriya bilinib parol ko'chdi) eski nusxasini yozib, yangi kalitni o'chirib yubormaydi — va aksincha.
    /// </summary>
    [Fact]
    public void A_write_keeps_what_another_process_saved_meanwhile()
    {
        var service = new AgentSecrets(_dir);
        var tray = new AgentSecrets(_dir);
        service.SetServerApiKey("eski-kalit");
        service.SetTerminalPassword("url:http://192.0.2.10", "pass");
        tray.ServerApiKey.Should().Be("eski-kalit");

        tray.SetServerApiKey("yangi-kalit");                          // Sozlamalar → JOIN (tray jarayoni)
        service.RenameTerminal("url:http://192.0.2.10", "S1");       // xizmat tick'i: seriya aniqlandi

        var file = new AgentSecrets(_dir);
        file.ServerApiKey.Should().Be("yangi-kalit", "xizmat eski kalitni qaytarib yozmadi");
        file.GetTerminalPassword("S1").Should().Be("pass");
        service.ServerApiKey.Should().Be("yangi-kalit", "yozuv faylning hozirgi holatidan");

        tray.SetTerminalPassword("S2", "pass-2");                     // tray (seriya ko'chishidan bexabar) — terminal qo'shdi
        file = new AgentSecrets(_dir);
        file.TerminalKeys.Should().BeEquivalentTo(["S1", "S2"], "xizmat ko'chirgani yo'qolmadi");
        file.HasTerminalPassword("url:http://192.0.2.10").Should().BeFalse("eski kalit qaytmadi");
        file.ServerApiKey.Should().Be("yangi-kalit");
    }

    [Fact]
    public void Schema_file_is_written_next_to_config_and_matches_docs()
    {
        _file.EnsureSchemaFile();
        var written = File.ReadAllText(Path.Combine(_dir, AgentConfigFile.SchemaFileName));
        written.Should().Be(AgentConfigSchema.Json);
        written.Should().Contain("\"enum\": [").And.Contain("\"button\"").And.Contain("\"maxLength\": 40").And.Contain("\"maxItems\": 10");

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "agent.schema.json")))
            dir = dir.Parent;
        dir.Should().NotBeNull("repo ildizi topilishi kerak");
        File.ReadAllText(Path.Combine(dir!.FullName, "docs", "agent.schema.json")).Should().Be(AgentConfigSchema.Json, "hujjat va kod bir xil sxema");
    }
}
