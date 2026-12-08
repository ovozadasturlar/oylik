using System.Reflection;
using System.Text.RegularExpressions;
using Oylik.Core.Domain;
using Oylik.Desktop.Resources;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Oylik.Desktop.Tests;

/// <summary>3 til: hech bir matn bo'sh emas, kirill/rus matnlarda tarjima qilinmagan lotin so'z qolmagan.</summary>
public sealed partial class LocalizationTests : IDisposable
{
    public static TheoryData<UiLanguage> Languages => new() { UiLanguage.UzLatn, UiLanguage.UzCyrl, UiLanguage.Ru };

    public void Dispose() => Strings.SetLanguage(UiLanguage.UzLatn);

    /// <summary>QR oynasi: qolgan vaqt hisoblagich sifatida («9 daq 54 s»), soat («09:54») kabi emas.</summary>
    [Theory]
    [InlineData(UiLanguage.UzLatn, 594, "Kod 9 daq 54 s dan keyin eskiradi")]
    [InlineData(UiLanguage.UzLatn, 40, "Kod 40 s dan keyin eskiradi")]
    [InlineData(UiLanguage.UzLatn, 600, "Kod 10 daq 0 s dan keyin eskiradi")]
    [InlineData(UiLanguage.UzCyrl, 594, "Код 9 дақ 54 с дан кейин эскиради")]
    [InlineData(UiLanguage.UzCyrl, 40, "Код 40 с дан кейин эскиради")]
    [InlineData(UiLanguage.Ru, 594, "Код истечёт через 9 мин 54 с")]
    [InlineData(UiLanguage.Ru, 40, "Код истечёт через 40 с")]
    public void Pairing_code_countdown_does_not_look_like_a_clock(UiLanguage language, int seconds, string expected)
    {
        Strings.SetLanguage(language);
        Strings.PairExpiresIn(TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(300)).Should().Be(expected);
    }

    /// <summary>Kirill/rus matnda ruxsat etilgan lotin: qisqartmalar, klaviatura, URL, dastur nomi.</summary>
    [GeneratedRegex(@"https?://\S+|oylik\.example\.uz|\b(OK|QR|URL|ID|API|Excel|Ctrl|Enter|Tab|Esc|Delete|F2|F|N|Google|Drive|localhost|Oylik|Wi|Fi|LAN|PDF|Telegram|Desktop|Face|Windows|Hikvision|JPEG|PNG|PIN|V|OY|pdf)\b")]
    private static partial Regex AllowedLatin();

    /// <summary>PDF: dasturning o'z matnlaridagi har bir belgi joylangan shriftlarda bor («?» ga almashmaydi).</summary>
    [Theory]
    [MemberData(nameof(Languages))]
    public void Every_text_is_covered_by_embedded_pdf_fonts(UiLanguage language)
    {
        Oylik.Desktop.Services.Payslips.PayslipPdf.EnsureInitialized();
        Strings.SetLanguage(language);
        var missing = AllTexts()
            .Where(t => t.Text is not null && !Oylik.Desktop.Services.Payslips.PdfText.IsCovered(t.Text.Replace("\n", "").Replace("\r", "").Replace("\t", "")))
            .Select(t => $"{t.Key}: {t.Text}")
            .ToList();
        missing.Should().BeEmpty();
    }

    [GeneratedRegex("[A-Za-z]")]
    private static partial Regex AnyLatin();

    private static readonly MonthKey Oct = new(2026, 10);
    private static readonly DateTimeOffset At = new(2026, 10, 12, 9, 41, 0, TimeSpan.FromHours(5));

    /// <summary>Strings'ning har bir public matni (property va metodlar — namunaviy argumentlar bilan).</summary>
    private static IEnumerable<(string Key, string? Text)> AllTexts()
    {
        var type = typeof(Strings);
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(string)))
            yield return (p.Name, (string?)p.GetValue(null));
        foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(string)))
            yield return (f.Name, (string?)f.GetValue(null));
        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.ReturnType == typeof(string) && !m.IsSpecialName))
        {
            if (m.Name is nameof(Strings.Domain) or nameof(Strings.ImportIssueText) or nameof(Strings.ImportError) or nameof(Strings.AuditField))
                continue; // quyida alohida tekshiriladi
            var args = m.GetParameters().Select(p => Sample(p.ParameterType)).ToArray();
            var key = m.GetParameters().Length == 0 ? m.Name : $"{m.Name}({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))})";
            yield return (key, (string?)m.Invoke(null, args));
        }
        foreach (var error in Enum.GetValues<DomainError>())
        {
            // Args — DomainError izohidagi tartibda: oy(lar) yoki xodim ismi
            object[] args = error switch
            {
                DomainError.LineExists => ["Олим"],
                DomainError.BranchInUse => ["1-tarmoq"],
                DomainError.ScheduleInUse => ["Қоровул"],
                DomainError.InvalidSchedule => ["Duration"],
                _ => [Oct, Oct.Previous()],
            };
            yield return ($"Domain.{error}", Strings.Domain(new DomainException(error, "", args)));
            yield return ($"Domain.{error}.1", Strings.Domain(new DomainException(error, "", args[0])));
        }
        foreach (var kind in Enum.GetValues<Oylik.Client.Excel.ImportIssueKind>())
            yield return ($"ImportIssue.{kind}", Strings.ImportError(new Oylik.Client.Excel.ImportIssue(kind, 7, "Оклад", "абв", 32, 6_000_000, 200_000, 30)));
        foreach (var field in new[] { "DaysWorked", "DailyRate", "MonthlySalary", "FullName", "Amount", "Status", "IsActive", "Created", "Added", "Removed", "Deleted", "Note", "DailyRateIsManual" })
            yield return ($"AuditField.{field}", Strings.AuditField(field));
        // 2.2: barcha holatlar va namuna shablonlar
        var weekly = new WorkSchedule { Id = WorkSchedule.SampleDaytimeId, Name = "Kunduzgi 08:00–17:00", WeekDays = WorkSchedule.MondayToSaturday, DurationMinutes = 540, BreakMinutes = 60 };
        yield return ("ScheduleSummary.Weekly", Strings.ScheduleSummary(weekly));
        yield return ("ScheduleName.Daytime", Strings.ScheduleName(weekly));
        yield return ("ScheduleName.Twelve", Strings.ScheduleName(new WorkSchedule { Id = WorkSchedule.SampleTwelveHoursId, Name = "12 soat 08:00–20:00" }));
        yield return ("ScheduleName.Null", Strings.ScheduleName(null));
        foreach (var policy in Enum.GetValues<OvertimePolicy>())
            yield return ($"OvertimePolicyName.{policy}", Strings.OvertimePolicyName(policy, 30_000));
        foreach (var kind in Enum.GetValues<ExcusedKind>())
            yield return ($"ExcusedName.{kind}", Strings.ExcusedName(kind));
        foreach (var role in Enum.GetValues<UserRole>())
            yield return ($"RoleName.{role}", Strings.RoleName(role));
        foreach (var role in Enum.GetValues<Oylik.Contracts.V2.UserRole>())
            yield return ($"RoleNameV2.{role}", Strings.RoleNameV2(role));
        foreach (var mode in Enum.GetValues<PayMode>())
            yield return ($"PayModeName.{mode}", Strings.PayModeName(mode));
        // Agent tray matnlari — Agent loyihasida (AgentStringsTests), desktop Strings'da agent turi yo'q (ArchitectureTests)
        for (var month = 1; month <= 12; month++)
            yield return ($"MonthName.{month}", Strings.MonthName(month));
        foreach (var day in Enum.GetValues<DayOfWeek>())
            yield return ($"WeekDay.{day}", Strings.WeekDayShort(day));
    }

    private static object? Sample(Type type) =>
        type == typeof(string) ? "Олим" :
        type == typeof(int) ? 3 :
        type == typeof(decimal) ? 47.5m :
        type == typeof(UserRole) ? UserRole.Accountant :
        type == typeof(Oylik.Contracts.V2.UserRole) ? Oylik.Contracts.V2.UserRole.Buxgalter :
        type == typeof(DateTimeOffset) ? At :
        type == typeof(DateTimeOffset?) ? At :
        type == typeof(DateOnly) ? new DateOnly(2026, 10, 12) :
        type == typeof(TimeSpan) ? TimeSpan.FromSeconds(421) :
        type == typeof(bool) ? true :
        type == typeof(bool?) ? false :
        type == typeof(MonthKey) ? Oct :
        type == typeof(Guid) ? new Guid("12345678-1234-1234-1234-123456789012") /* raqamlar — lotin harfsiz */ :
        type == typeof(IEnumerable<MonthKey>) ? new[] { Oct, new MonthKey(2026, 11) } :
        type == typeof(DayOfWeek) ? DayOfWeek.Monday :
        type == typeof(UiLanguage) ? UiLanguage.Ru :
        type == typeof(AttendanceEventType) ? AttendanceEventType.In :
        type == typeof(Branch) ? new Branch { Name = "1-tarmoq" } :
        type == typeof(Oylik.Contracts.TerminalCommandType) ? Oylik.Contracts.TerminalCommandType.CaptureFace :
        type == typeof(Oylik.Contracts.TerminalCommandStatus) ? Oylik.Contracts.TerminalCommandStatus.Running :
        type == typeof(WorkSchedule) ? new WorkSchedule { Id = WorkSchedule.SampleDailyId, Name = "Sutkalik 08:00–08:00, kun ora", Kind = ScheduleKind.Cycle, DurationMinutes = 1440 } :
        type == typeof(PayMode) ? PayMode.Schedule :
        type == typeof(long) ? 6_000_000L :
        type == typeof(PayslipLike) ? new PayslipLike(6_000_000, 10_800, 10_350, 33_333.33m, 5_750_000) :
        type == typeof(OvertimePolicy) ? OvertimePolicy.Multiplier :
        type == typeof(ExcusedKind) ? ExcusedKind.Paid :
        type == typeof(DateOnly?) ? new DateOnly(2026, 10, 1) :
        type == typeof(PayrollLine) ? new PayrollLine { PayMode = PayMode.Schedule, MonthlySalary = 6_000_000, PlannedMinutes = 10_800, WorkedMinutes = 10_350, OvertimeMinutes = 90, OvertimePay = 75_000, BasePay = 5_750_000, OvertimePolicy = OvertimePolicy.Multiplier, OvertimeValue = 1.5m } :
        // B2.6: server ogohlantirishlari o'zbekcha matn (tarjimasiz) — namunada bo'sh
        type == typeof(Oylik.Contracts.V2.ImportResponse) ? new Oylik.Contracts.V2.ImportResponse(3, 2, 57, 1, []) :
        type == typeof(Oylik.Contracts.V2.PaySheetRowDto) ? new Oylik.Contracts.V2.PaySheetRowDto(Guid.Empty, "Сардор", "3", null, Oylik.Contracts.V2.CalcMode.Schedule, 8_000_000, 0, 46_296, 0, 10_350, 2_400_000, 0, 0, 2_400_000, [], []) :
        type == typeof(Oylik.Contracts.V2.ExportRowDto) ? new Oylik.Contracts.V2.ExportRowDto("Сардор", "3", null, 8_000_000, 0, 0, 0, null, Oylik.Contracts.V2.CalcMode.Schedule, 2_400_000, 2_400_000, 10_350, 46_296) :
        type == typeof(Oylik.Client.Excel.ImportIssue) ? new Oylik.Client.Excel.ImportIssue(Oylik.Client.Excel.ImportIssueKind.DailyComputed, 7, "Оклад", "абв", 32, 6_000_000, 200_000, 30) :
        throw new NotSupportedException($"Strings testiga namunaviy {type} qo'shing");

    [Theory]
    [MemberData(nameof(Languages))]
    public void Every_text_exists_in_every_language(UiLanguage language)
    {
        Strings.SetLanguage(language);
        var texts = AllTexts().ToList();

        texts.Should().HaveCountGreaterThan(250);
        texts.Where(t => string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Key).Should().BeEmpty();
        Strings.LanguageNames.Should().HaveCount(Enum.GetValues<UiLanguage>().Length);
    }

    [Theory]
    [InlineData(UiLanguage.UzCyrl)]
    [InlineData(UiLanguage.Ru)]
    public void Cyrillic_and_russian_texts_have_no_untranslated_latin(UiLanguage language)
    {
        Strings.SetLanguage(language);
        var leftovers = AllTexts()
            .Select(t => (t.Key, Remaining: AllowedLatin().Replace(t.Text ?? "", "")))
            .Where(t => AnyLatin().IsMatch(t.Remaining))
            .Select(t => $"{t.Key}: {t.Remaining}");
        leftovers.Should().BeEmpty();
    }

    /// <summary>
    /// Lotin o'zbek matnida kirill harf yo'q (masalan «olingunча» — «ч» adashib kirgan). Kirill — faqat atayin:
    /// namunaviy parametrlar (ism «Олим», jadval nomi «Қоровул», import xatosi qiymati «абв»), Excel ustun sarlavhalari (mijoz shabloni bilan bir xil) va boshqa ro'yxatdagilar.
    /// </summary>
    [Fact]
    public void Latin_uzbek_texts_have_no_cyrillic_letters()
    {
        Strings.SetLanguage(UiLanguage.UzLatn);
        var leftovers = AllTexts()
            .Select(t => (t.Key, Remaining: AllowedCyrillic().Replace(t.Text ?? "", "")))
            .Where(t => AnyCyrillic().IsMatch(t.Remaining))
            .Select(t => $"{t.Key}: {t.Remaining}");
        leftovers.Should().BeEmpty();
    }

    /// <summary>Bitta so'z ichida lotin va kirill aralash bo'lmasin — har uchala tilda (ko'zga ko'rinmaydigan xato). «Excel'дан» — apostrof so'zni ajratadi.</summary>
    [Theory]
    [MemberData(nameof(Languages))]
    public void No_word_mixes_latin_and_cyrillic_letters(UiLanguage language)
    {
        Strings.SetLanguage(language);
        var mixed = AllTexts()
            .SelectMany(t => Words().Matches(t.Text ?? "").Select(w => (t.Key, Word: w.Value)))
            .Where(w => AnyLatin().IsMatch(w.Word) && AnyCyrillic().IsMatch(w.Word))
            .Select(w => $"{w.Key}: {w.Word}");
        mixed.Should().BeEmpty();
    }

    [GeneratedRegex(@"[\p{IsCyrillic}]")]
    private static partial Regex AnyCyrillic();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Words();

    /// <summary>Lotin o'zbek matnida atayin kirill: namunaviy ism parametri va Excel sarlavhalari (<see cref="Strings.ColName"/> va h.k.).</summary>
    [GeneratedRegex(@"Олим|Қоровул|абв|№|Ишчилар|Оклад|Сумма|Кун|Жами|Аванс|Колдик")]
    private static partial Regex AllowedCyrillic();

    [Fact]
    public void Russian_differs_from_uzbek_and_domain_errors_are_translated()
    {
        Strings.SetLanguage(UiLanguage.UzLatn);
        var latn = AllTexts().ToDictionary(t => t.Key, t => t.Text);
        Strings.SetLanguage(UiLanguage.Ru);
        var ru = AllTexts().ToDictionary(t => t.Key, t => t.Text);

        ru.Keys.Should().BeEquivalentTo(latn.Keys);
        Strings.NavAttendance.Should().Be("Посещаемость");
        Strings.RemainderSum.Should().Be("Остаток");
        Strings.Domain(new DomainException(DomainError.PeriodClosed, "Oktabr 2026 yopilgan", Oct)).Should().Be("Октябрь 2026 закрыт — изменения невозможны.");
        foreach (var error in Enum.GetValues<DomainError>())
            Strings.Domain(new DomainException(error, "LOG", Oct)).Should().NotBe("LOG", $"{error} tarjimasi yo'q");
    }

    /// <summary>
    /// 0.3.4 (E6): yo'l-ko'rsatma matnlari haqiqiy tugma va bo'lim nomini aytadi — «Ulanish kodi yaratish» tugmasi yo'q edi, «Server va
    /// telefon» bo'limi «Telefonlar» deb nomlangan.
    /// </summary>
    [Theory]
    [MemberData(nameof(Languages))]
    public void Hints_name_the_real_button_and_section(UiLanguage language)
    {
        Strings.SetLanguage(language);
        Strings.SetupModeJoinHint.Should().Contain("«" + Strings.CreateDesktopJoinCode + "»");
        Strings.NoAttendance.Should().Contain("→ " + Strings.PhonesSection + ")");
    }

    /// <summary>PDF fayl nomi har tilda «.pdf» bilan tugaydi — kirill transliteratsiyasi kengaytmaga tegmaydi (avval «.пдф» edi).</summary>
    [Theory]
    [MemberData(nameof(Languages))]
    public void Pdf_file_names_keep_the_pdf_extension(UiLanguage language)
    {
        Strings.SetLanguage(language);
        var month = new MonthKey(2026, 10);
        string[] names = [Strings.PdfSheetFileName(month, null), Strings.PdfSheetFileName(month, "Bosh ofis"), Strings.PdfFileName(month, "Олим ака", 9)];
        names.Should().AllSatisfy(n => n.Should().EndWith(".pdf"));
        names[0].Should().Be(language switch
        {
            UiLanguage.UzLatn => "Vedomost 2026-10.pdf",
            UiLanguage.UzCyrl => "Ведомост 2026-10.pdf",
            _ => "Ведомость 2026-10.pdf",
        });
    }

    [Fact]
    public void Schedule_texts_hours_and_rates()
    {
        Strings.SetLanguage(UiLanguage.UzLatn);
        Strings.HoursMinutes(10_350).Should().Be("172:30");
        Strings.HoursMinutes(5).Should().Be("0:05");
        Strings.Rate(6_000_000m / 180).Should().Be("33 333,33");
        var weekly = new WorkSchedule { Name = "x", WeekDays = WorkSchedule.MondayToSaturday, StartTime = new(8, 0), DurationMinutes = 540, BreakMinutes = 60 };
        Strings.ScheduleSummary(weekly).Should().Be("Du–Sh · 08:00–17:00 (9:00) · tanaffus 1:00");
        var cycle = new WorkSchedule { Name = "x", Kind = ScheduleKind.Cycle, CycleWorkDays = 1, CycleOffDays = 1, StartTime = new(8, 0), DurationMinutes = 1440 };
        Strings.ScheduleSummary(cycle).Should().Be("1/1 · 08:00–08:00 (24:00)");
        Strings.SetLanguage(UiLanguage.Ru);
        Strings.ScheduleName(new WorkSchedule { Id = WorkSchedule.SampleDailyId, Name = "Sutkalik 08:00–08:00, kun ora" }).Should().Be("Сутки 08:00–08:00, через день");
        Strings.ScheduleName(new WorkSchedule { Id = WorkSchedule.SampleDailyId, Name = "Qorovullar" }).Should().Be("Qorovullar", "nomi o'zgartirilgan — tarjima qilinmaydi");
        Strings.ScheduleSummary(weekly).Should().Be("Пн–Сб · 08:00–17:00 (9:00) · перерыв 1:00");
    }

    [Fact]
    public void Excel_column_headers_are_the_same_in_every_language()
    {
        // Oylik jadvali ustunlari namuna Excel shabloni bilan aynan — til almashganda o'zgarmaydi.
        string[] Headers() => [Strings.ColNo, Strings.ColSalary, Strings.ColName, Strings.ColDaily, Strings.ColDays, Strings.ColTotal, Strings.ColAdvance, Strings.ColRemainder];
        Strings.SetLanguage(UiLanguage.UzLatn);
        var latn = Headers();
        Strings.SetLanguage(UiLanguage.Ru);
        Headers().Should().Equal(latn);
    }

    [Theory]
    [InlineData("O'chirish", "Ўчириш")]
    [InlineData("Ro'yxatdan o'tish kaliti", "Рўйхатдан ўтиш калити")]
    [InlineData("Qorong'i", "Қоронғи")]
    [InlineData("Yorug'", "Ёруғ")]
    [InlineData("Ma'lumotlar papkasini ochish", "Маълумотлар папкасини очиш")]
    [InlineData("Yetim Ketdi — Keldi topilmadi", "Етим Кетди — Келди топилмади")]
    [InlineData("Excel'ga eksport", "Excel'га экспорт")]
    [InlineData("Hozir sinxronlash", "Ҳозир синхронлаш")]
    [InlineData("sinxronizatsiya", "синхронизация")]
    [InlineData("Kunlikni qo'lda kiritsangiz", "Кунликни қўлда киритсангиз")]
    [InlineData("Oylik ilovasini oching", "Oylik иловасини очинг")]
    [InlineData("Hali bog'langan telefon yo'q.", "Ҳали боғланган телефон йўқ.")]
    [InlineData("Kompyuter ID", "Компьютер ID")]
    [InlineData("Qidirish (Ctrl+F)", "Қидириш (Ctrl+F)")]
    [InlineData("JAMI", "ЖАМИ")]
    [InlineData("Yangi xodim", "Янги ходим")]
    [InlineData("Shu yerda", "Шу ерда")]
    [InlineData("Hozir backup olish", "Ҳозир бэкап олиш")]
    [InlineData("masalan http://192.168.1.10:5000", "масалан http://192.168.1.10:5000")]
    [InlineData("Voqea", "Воқеа")]
    [InlineData("ta'sir", "таъсир")]
    [InlineData("Lokal manzil (Wi-Fi/LAN)", "Локал манзил (Wi-Fi/LAN)")]
    public void Latin_to_cyrillic_transliteration(string latin, string cyrillic) =>
        UzCyrillic.FromLatin(latin).Should().Be(cyrillic);

    [Fact]
    public void Interpolated_values_are_not_transliterated()
    {
        Strings.SetLanguage(UiLanguage.UzCyrl);
        Strings.ConfirmDeactivateDevice("Qorovul-1").Should().StartWith("«Qorovul-1» узилсинми?");
        Strings.Month(Oct).Should().Be("Октябрь 2026");
        Strings.SetLanguage(UiLanguage.UzLatn);
        Strings.Month(Oct).Should().Be("Oktabr 2026");
    }

    [Fact]
    public void Loc_switches_live_and_raises_indexer_change()
    {
        Strings.SetLanguage(UiLanguage.UzLatn);
        var loc = Loc.Instance;
        var changed = new List<string?>();
        loc.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var languageEvents = 0;
        void OnChanged() => languageEvents++;
        Strings.LanguageChanged += OnChanged;
        try
        {
            loc["NavAttendance"].Should().Be("Davomat");
            loc["ColSalary"].Should().Be("Оклад");

            Strings.SetLanguage(UiLanguage.Ru);
            changed.Should().Contain("Item[]");
            loc["NavAttendance"].Should().Be("Посещаемость");
            loc["ThemeDark"].Should().Be("Тёмная");

            Strings.SetLanguage(UiLanguage.UzCyrl);
            loc["NavAttendance"].Should().Be("Давомат");

            var before = languageEvents;
            Strings.SetLanguage(UiLanguage.UzCyrl); // o'zgarmadi — hodisa yo'q
            languageEvents.Should().Be(before);
            languageEvents.Should().Be(2);
            loc["NoSuchKey"].Should().Be("#NoSuchKey#");
        }
        finally
        {
            Strings.LanguageChanged -= OnChanged;
        }
    }

    [GeneratedRegex(@"\{r:T (\w+)\}")]
    private static partial Regex XamlKey();

    private static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>src/Oylik.Desktop (build chiqishi boshqa joyda bo'lishi mumkin — manba fayl yo'lidan).</summary>
    private static string DesktopDir()
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(SourceFile())!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Oylik.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull();
        return Path.Combine(dir!.FullName, "src", "Oylik.Desktop");
    }

    private static List<string> DesktopSources(string pattern) =>
        Directory.GetFiles(DesktopDir(), pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();

    [Fact]
    public void Every_xaml_text_key_exists()
    {
        // B2.8: eski Views/ ketdi — butun Desktop (V2/, App.axaml)
        var xamlFiles = DesktopSources("*.axaml");
        var keys = xamlFiles
            .SelectMany(f => XamlKey().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Key: m.Groups[1].Value)))
            .ToList();

        keys.Should().HaveCountGreaterThan(100);
        keys.Where(k => !Loc.Has(k.Key)).Select(k => $"{k.File}: {k.Key}").Should().BeEmpty();
        xamlFiles.Where(f => File.ReadAllText(f).Contains("x:Static r:Strings.") &&
                File.ReadAllText(f).Split("x:Static r:Strings.").Skip(1).Any(part => !part.StartsWith("Col") && !part.StartsWith("AppName")))
            .Should().BeEmpty("tarjima qilinadigan matnlar jonli bo'lishi uchun {r:T ...} bilan bog'lanadi");
    }

    /// <summary>
    /// B2.8d: har kalit ishlatiladi — Desktop manbasida (`Strings.X`, `{r:T X}`, `r:Strings.X`) yoki Strings.cs ichida boshqa matn
    /// orqali (MonthName, RoleName kabi yordamchilar). Eski qobiq ketgach 146 ta o'lik kalit o'chirildi; yangisi qolmasin.
    /// </summary>
    [Fact]
    public void Every_string_key_is_used_by_the_desktop()
    {
        var stringsFile = Path.Combine(DesktopDir(), "Resources", "Strings.cs");
        var others = string.Join("\n", DesktopSources("*.cs").Concat(DesktopSources("*.axaml"))
            .Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(stringsFile), StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText));
        var referenced = Regex.Matches(others, @"\bStrings\.(\w+)").Select(m => m.Groups[1].Value)
            .Concat(XamlKey().Matches(others).Select(m => m.Groups[1].Value))
            .ToHashSet();
        var self = File.ReadAllText(stringsFile);

        var keys = typeof(Strings).GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m is PropertyInfo or FieldInfo || m is MethodInfo { IsSpecialName: false })
            .Select(m => m.Name)
            .Distinct()
            .ToList();
        keys.Should().HaveCountGreaterThan(400, "reflection haqiqiy Strings klassini ko'ryapti");
        referenced.Should().Contain("NavPayroll", "manba skaneri ishlayapti");

        bool UsedInside(string key)
        {
            var all = Regex.Matches(self, $@"\b{key}\b").Count;
            var declarations = Regex.Matches(self, $@"(static|const)\s[^=;(\n]*\b{key}\s*(=>|\(|=)").Count;
            return all > declarations;
        }
        keys.Where(k => !referenced.Contains(k) && !UsedInside(k))
            .Should().BeEmpty("ishlatilmagan matn Strings.cs dan o'chiriladi (3 tili bilan birga)");
    }

    [Theory]
    [InlineData("uz-Latn", UiLanguage.UzLatn)]
    [InlineData("uz-Cyrl", UiLanguage.UzCyrl)]
    [InlineData("ru", UiLanguage.Ru)]
    [InlineData(null, UiLanguage.UzLatn)]
    [InlineData("xx", UiLanguage.UzLatn)]
    public void Language_codes_round_trip(string? code, UiLanguage expected)
    {
        UiLanguages.Parse(code).Should().Be(expected);
        UiLanguages.Parse(UiLanguages.Code(expected)).Should().Be(expected);
    }
}
