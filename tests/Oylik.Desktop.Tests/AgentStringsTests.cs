extern alias agent;

using System.Reflection;
using System.Text.RegularExpressions;
using Oylik.Data.Agent;
using Oylik.Data.Sync;
using AgentLanguage = agent::Oylik.Agent.Resources.AgentLanguage;
using AgentLanguages = agent::Oylik.Agent.Resources.AgentLanguages;
using AgentSettingsWindow = agent::Oylik.Agent.SettingsWindow;
using AgentStrings = agent::Oylik.Agent.Resources.AgentStrings;

namespace Oylik.Desktop.Tests;

/// <summary>
/// Bosqich 8 §6a: agent matnlari Agent loyihasida (AgentStrings — 3 til aniq ustun bilan, Desktop Strings/Localization'siz).
/// Har matn har tilda bor; kirill/rus matnda tarjimasiz lotin so'z yo'q (ruxsat: qisqartma, URL, fayl/dastur nomlari); lotinda kirill yo'q;
/// tray holat qatorlari va real-time indikatori barcha tarmoqlarda; til kodi agent.db qiymatidan.
/// </summary>
public sealed partial class AgentStringsTests : IDisposable
{
    public static TheoryData<AgentLanguage> Languages => new() { AgentLanguage.UzLatn, AgentLanguage.UzCyrl, AgentLanguage.Ru };

    public void Dispose() => AgentStrings.SetLanguage(AgentLanguage.UzLatn);

    private static readonly DateTimeOffset At = new(2026, 10, 12, 9, 41, 0, TimeSpan.FromHours(5));

    private static readonly AgentStatus Ok = new()
    {
        TerminalEnabled = true, TerminalConnected = true, LastPollAt = At, TodayEvents = 12,
        ServerConfigured = true, LastSyncAt = At, UpdatedAt = At,
    };

    [GeneratedRegex(@"https?://\S+|agent\.secrets|agent\.json|autoClockFix|initialLookBackDays|\b(OK|QR|URL|ID|API|Oylik|Wi|Fi|LAN|Windows|Agent|N|Terminal|true|false)\b")]
    private static partial Regex AllowedLatin();

    [GeneratedRegex("[A-Za-z]")]
    private static partial Regex AnyLatin();

    [GeneratedRegex("[Ѐ-ӿ]")]
    private static partial Regex AnyCyrillic();

    /// <summary>AgentStrings'ning har bir public matni (property va metodlar — namunaviy argumentlar bilan).</summary>
    private static IEnumerable<(string Key, string? Text)> AllTexts()
    {
        var type = typeof(AgentStrings);
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(string)))
            yield return (p.Name, (string?)p.GetValue(null));
        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.ReturnType == typeof(string) && !m.IsSpecialName))
        {
            var args = m.GetParameters().Select(p => Sample(p.ParameterType)).ToArray();
            yield return (m.GetParameters().Length == 0 ? m.Name : $"{m.Name}({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))})", (string?)m.Invoke(null, args));
        }
        var states = new (string Name, AgentStatus Status)[]
        {
            ("Off", Ok with { TerminalEnabled = false, ServerConfigured = false }),
            ("Lost", Ok with { TerminalConnected = false, SyncError = "timeout" }),
            ("Never", Ok with { TerminalConnected = false, LastPollAt = null, LastSyncAt = null, SyncError = "timeout" }),
            ("NotSynced", Ok with { LastSyncAt = null }),
            ("Connected", Ok with { Realtime = RealtimeState.Connected }),
        };
        foreach (var (name, status) in states)
        {
            yield return ($"AgentTerminalLine.{name}", AgentStrings.AgentTerminalLine(status));
            yield return ($"AgentServerLine.{name}", AgentStrings.AgentServerLine(status));
            if (status.ServerConfigured)
                yield return ($"AgentRealtimeLine.{name}", AgentStrings.AgentRealtimeLine(status));
        }
        foreach (var mode in TerminalModes.All)
        {
            yield return ($"ModeName.{mode}", AgentStrings.AgentTerminalModeName(mode));
            yield return ($"ModeShort.{mode}", AgentStrings.AgentTerminalModeShort(mode));
        }
        foreach (var command in Enum.GetValues<Oylik.Contracts.TerminalCommandType>())
            yield return ($"CommandName.{command}", AgentStrings.AgentCommandName(command));
    }

    /// <summary>Til nomlari har tilda o'z yozuvida — lotin/kirill tekshiruvidan chiqariladi.</summary>
    private static bool IsLanguageName(string key) => key.StartsWith("AgentLanguageName", StringComparison.Ordinal);

    private static object? Sample(Type type) =>
        type == typeof(string) ? "Олим" :
        type == typeof(int) ? 3 :
        type == typeof(DateTimeOffset) ? At :
        type == typeof(AgentStatus) ? Ok :
        type == typeof(TerminalMode) ? TerminalMode.Button :
        type == typeof(AgentLanguage) ? AgentLanguage.UzLatn :
        type == typeof(Oylik.Contracts.TerminalCommandType) ? Oylik.Contracts.TerminalCommandType.CaptureFace :
        throw new NotSupportedException($"AgentStrings testiga namunaviy {type} qo'shing");

    [Theory]
    [MemberData(nameof(Languages))]
    public void Every_text_exists_in_every_language(AgentLanguage language)
    {
        AgentStrings.SetLanguage(language);
        var texts = AllTexts().ToList();
        texts.Should().HaveCountGreaterThan(100);
        texts.Where(t => string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Key).Should().BeEmpty();
    }

    [Theory]
    [InlineData(AgentLanguage.UzCyrl)]
    [InlineData(AgentLanguage.Ru)]
    public void Cyrillic_and_russian_texts_have_no_untranslated_latin(AgentLanguage language)
    {
        AgentStrings.SetLanguage(language);
        var leftovers = AllTexts()
            .Where(t => !IsLanguageName(t.Key))
            .Select(t => (t.Key, Remaining: AllowedLatin().Replace(t.Text ?? "", "")))
            .Where(t => AnyLatin().IsMatch(t.Remaining))
            .Select(t => $"{t.Key}: {t.Remaining}");
        leftovers.Should().BeEmpty();
    }

    [Fact]
    public void Latin_texts_have_no_cyrillic_letters()
    {
        AgentStrings.SetLanguage(AgentLanguage.UzLatn);
        var leftovers = AllTexts()
            .Where(t => !IsLanguageName(t.Key))
            .Select(t => (t.Key, Remaining: (t.Text ?? "").Replace("Олим", ""))) // argument «Олим» atayin kirill
            .Where(t => AnyCyrillic().IsMatch(t.Remaining))
            .Select(t => $"{t.Key}: {t.Remaining}");
        leftovers.Should().BeEmpty();
    }

    [Fact]
    public void Languages_differ_and_switch_at_runtime()
    {
        var perLanguage = AgentLanguages.All.ToDictionary(l => l, l => { AgentStrings.SetLanguage(l); return AgentStrings.AgentSettingsTitle; });
        perLanguage.Values.Distinct().Should().HaveCount(3, "uch til uch xil matn");
        perLanguage[AgentLanguage.UzCyrl].Should().Be("Oylik агент — созламалар");
        perLanguage[AgentLanguage.Ru].Should().Be("Oylik агент — настройки");
        AgentLanguages.Parse("uz-Cyrl").Should().Be(AgentLanguage.UzCyrl);
        AgentLanguages.Parse("ru").Should().Be(AgentLanguage.Ru);
        AgentLanguages.Parse(null).Should().Be(AgentLanguage.UzLatn);
        AgentLanguages.Code(AgentLanguage.UzCyrl).Should().Be("uz-Cyrl");
        AgentStrings.SetLanguage(AgentLanguage.UzLatn);
        var changed = 0;
        Action handler = () => changed++;
        AgentStrings.LanguageChanged += handler;
        AgentStrings.SetLanguage(AgentLanguage.Ru);
        AgentStrings.SetLanguage(AgentLanguage.Ru);
        AgentStrings.LanguageChanged -= handler;
        changed.Should().Be(1, "o'sha til — hodisa yo'q");
    }

    [Fact]
    public void Join_check_text_warns_about_switching_and_caps_the_mismatch_list()
    {
        // B4 (G1/G3): tasdiq oynasi matni — o'tish ogohlantirishi, xodimlar soni, mos kelmaganlar (10 tagacha), tekshirilmagan terminal.
        AgentStrings.SetLanguage(AgentLanguage.UzLatn);
        var mismatches = Enumerable.Range(1, 12).Select(i => new AgentJoinMismatch(i.ToString(System.Globalization.CultureInfo.InvariantCulture), $"Xodim {i}", i == 1 ? "Boshqa ism" : null)).ToList();
        var text = AgentSettingsWindow.JoinCheckText(new AgentJoinCheck(Guid.NewGuid(), SwitchingInstallation: true, Employees: 5, Terminals: 2, TerminalUsers: 12,
            mismatches, [new AgentJoinUnchecked("Garaj", "javob bermadi")]));
        text.Should().StartWith("Boshqa o'rnatmaga o'tish: oldingi tanishlar qayta yuborilmaydi.");
        text.Should().Contain("Yangi o'rnatmada faol xodimlar: 5.").And.Contain("Mos kelmaganlar (12):")
            .And.Contain("• tabel 1: terminalda «Xodim 1», o'rnatmada «Boshqa ism»")
            .And.Contain("• tabel 2 («Xodim 2») — o'rnatmada yo'q")
            .And.Contain("… yana 2 ta").And.Contain("Terminal «Garaj» tekshirilmadi: javob bermadi");
        text.Should().NotContain("tabel 11 ", "ro'yxat 10 tagacha");
        AgentSettingsWindow.JoinCheckText(new AgentJoinCheck(Guid.NewGuid(), false, 3, 1, 3, [], []))
            .Should().Be("Yangi o'rnatmada faol xodimlar: 3.\nTerminal foydalanuvchilari tabel va ism bo'yicha mos keladi.");
        AgentStrings.SetLanguage(AgentLanguage.Ru);
        AgentSettingsWindow.JoinCheckText(new AgentJoinCheck(Guid.NewGuid(), true, 0, 1, 0, [], []))
            .Should().StartWith("Переход на другую установку: прежние отметки повторно не отправляются.");
    }

    [Fact]
    public void Realtime_indicator_and_tray_lines_follow_status()
    {
        AgentStrings.SetLanguage(AgentLanguage.UzLatn);
        AgentStrings.SyncIndicatorOf(Ok with { Realtime = RealtimeState.Connected }).Should().Be(SyncIndicator.Realtime);
        AgentStrings.SyncIndicatorOf(Ok with { Realtime = RealtimeState.Disconnected }).Should().Be(SyncIndicator.Polling);
        AgentStrings.SyncIndicatorOf(Ok with { SyncError = "timeout" }).Should().Be(SyncIndicator.Offline);
        AgentStrings.AgentRealtimeLine(Ok with { Realtime = RealtimeState.Connected }).Should().Contain("🟢");
        AgentStrings.AgentTerminalLine(Ok).Should().StartWith("Terminal: ulangan · oxirgi ");
        AgentStrings.AgentTerminalLine(Ok with { TerminalEnabled = false }).Should().Be("Terminal: o'chiq");
        AgentStrings.AgentServerLine(Ok with { ServerConfigured = false }).Should().Be("Server: ulanmagan — agentni serverga ulang (Sozlamalar…)", "A2: tray nima qilishni aytadi");
        AgentStrings.JoinedInstallation.Should().Be("Ulandi.", "A3: agent xodim yaratmaydi — tabel diapazoni haqida gap yo'q");
        AgentStrings.AgentSettingsServerHint.Should().StartWith("Asosiy kompyuterda Oylik → Sozlamalar → «Ulanish kodi» → «Agent uchun kod»", "desktopdagi tugmalar nomi");
        AgentStrings.AgentStandaloneRunningInstall.Should().Contain("«Chiqish (agentni to'xtatish)»");
        AgentStrings.AgentEventsToday(12).Should().Be("Bugun: 12 ta voqea");
        AgentStrings.SetLanguage(AgentLanguage.UzCyrl);
        AgentStrings.AgentEventsToday(12).Should().Be("Бугун: 12 та воқеа");
        AgentStrings.AgentTerminalModeShort(TerminalMode.In).Should().Be("Фақат кириш");
    }
}
