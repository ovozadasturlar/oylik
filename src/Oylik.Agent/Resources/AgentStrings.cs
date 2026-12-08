using Oylik.Data.Agent;
using Oylik.Data.Sync;

namespace Oylik.Agent.Resources;

/// <summary>Agent UI tili (tray/sozlamalar): agent.db `Language` ("uz-Latn" / "uz-Cyrl" / "ru") — desktop tanlagan til.</summary>
public enum AgentLanguage
{
    UzLatn,
    UzCyrl,
    Ru,
}

public static class AgentLanguages
{
    public static readonly IReadOnlyList<AgentLanguage> All = [AgentLanguage.UzLatn, AgentLanguage.UzCyrl, AgentLanguage.Ru];

    public static string Code(AgentLanguage language) => language switch
    {
        AgentLanguage.UzCyrl => "uz-Cyrl",
        AgentLanguage.Ru => "ru",
        _ => "uz-Latn",
    };

    /// <summary>"uz-Latn" / "uz-Cyrl" / "ru" (yoki qisqa "latn", "cyrl"); noma'lum — lotin.</summary>
    public static AgentLanguage Parse(string? code) => code?.Trim().ToLowerInvariant() switch
    {
        "uz-cyrl" or "cyrl" or "uz-cyrillic" => AgentLanguage.UzCyrl,
        "ru" or "ru-ru" => AgentLanguage.Ru,
        _ => AgentLanguage.UzLatn,
    };
}

/// <summary>
/// Bosqich 8 §6a: agentning BARCHA UI matnlari — Desktop `Strings.cs` dan ko'chirildi (desktop agent turlarini bilmaydi, agent desktop
/// resurslarini link qilmaydi — ArchitectureTests). Uch til aniq ustun bilan: lotin, kirill, rus (kirill avval UzCyrillic transliteratsiyasi
/// bilan olinar edi — bir marta hisoblanib shu yerga yozildi; yangi matn qo'shilsa kirillini qo'lda yozing). Katalog va generator:
/// scratch `gen_agent_strings.py` (oy-agent sessiyasi) — faylni qo'lda ham tahrirlash mumkin.
/// </summary>
public static class AgentStrings
{
    public static AgentLanguage Language { get; private set; }

    /// <summary>Til almashdi — oyna/tray matnlarini qayta hisoblaydi.</summary>
    public static event Action? LanguageChanged;

    public static void SetLanguage(AgentLanguage language)
    {
        if (Language == language)
            return;
        Language = language;
        LanguageChanged?.Invoke();
    }

    private static string L(string uz, string cyr, string ru) => Language switch
    {
        AgentLanguage.UzCyrl => cyr,
        AgentLanguage.Ru => ru,
        _ => uz,
    };

    private static string F(string uz, string cyr, string ru) => L(uz, cyr, ru);

    public static string Yes => L("Ha", "Ҳа", "Да");
    public static string No => L("Yo'q", "Йўқ", "Нет");
    public static string LocalServerUrl => L("Lokal manzil (Wi-Fi/LAN)", "Локал манзил (Wi-Fi/LAN)", "Локальный адрес (Wi-Fi/LAN)");
    public static string GlobalServerUrl => L("Global manzil (domen)", "Глобал манзил (домен)", "Глобальный адрес (домен)");
    public static string ServerUrlRequired => L("Kamida bitta manzilni kiriting — lokal yoki global.", "Камида битта манзилни киритинг — локал ёки глобал.", "Укажите хотя бы один адрес — локальный или глобальный.");
    public static string ServerUrlInvalid => L("Server URL noto'g'ri (masalan: https://oylik.example.uz yoki http://192.168.1.10:5000).", "Сервер URL нотўғри (масалан: https://oylik.example.uz ёки http://192.168.1.10:5000).", "Неверный URL сервера (например: https://oylik.example.uz или http://192.168.1.10:5000).");
    public static string JoinInstallationIdLabel => L("Asosiy kompyuter ID", "Асосий компьютер ID", "ID основного компьютера");
    public static string JoinCodeLabel => L("Ulanish kodi", "Уланиш коди", "Код подключения");
    public static string JoinButton => L("Ulanish", "Уланиш", "Подключиться");
    public static string JoinInstallationIdInvalid => L("Asosiy kompyuter ID noto'g'ri.", "Асосий компьютер ID нотўғри.", "Неверный ID основного компьютера.");
    public static string JoinCodeRequired => L("Ulanish kodini kiriting.", "Уланиш кодини киритинг.", "Введите код подключения.");
    public static string JoinCodeWrong => L("Kod yoki kompyuter ID noto'g'ri.", "Код ёки компьютер ID нотўғри.", "Неверный код или ID компьютера.");
    public static string JoinCodeUsed => L("Bu kod allaqachon ishlatilgan — yangisini yarating.", "Бу код аллақачон ишлатилган — янгисини яратинг.", "Этот код уже использован — создайте новый.");
    public static string JoinCodeExpired => L("Kod muddati o'tgan — yangisini yarating.", "Код муддати ўтган — янгисини яратинг.", "Срок действия кода истёк — создайте новый.");
    public static string JoinTooManyAttempts => L("Urinishlar ko'p — bir daqiqadan keyin qayta urining.", "Уринишлар кўп — бир дақиқадан кейин қайта урининг.", "Слишком много попыток — повторите через минуту.");
    public static string SaveServerAddresses => L("Manzillarni saqlash", "Манзилларни сақлаш", "Сохранить адреса");
    public static string TerminalUrlLabel => L("Terminal manzili (masalan 192.168.1.2)", "Терминал манзили (масалан 192.168.1.2)", "Адрес терминала (например 192.168.1.2)");
    public static string TerminalPasswordLabel => L("Admin paroli", "Админ пароли", "Пароль администратора");
    public static string TerminalEnabledLabel => L("Terminaldan davomat o'qilsin", "Терминалдан давомат ўқилсин", "Считывать посещаемость с терминала");
    public static string TerminalTest => L("Tekshirish", "Текшириш", "Проверить");
    public static string TerminalSave => L("Saqlash", "Сақлаш", "Сохранить");
    public static string TerminalUrlRequired => L("Terminal manzilini kiriting.", "Терминал манзилини киритинг.", "Введите адрес терминала.");
    public static string TerminalPasswordRequired => L("Admin parolini kiriting.", "Админ паролини киритинг.", "Введите пароль администратора.");
    public static string TerminalSaved => L("Terminal sozlamalari saqlandi.", "Терминал созламалари сақланди.", "Настройки терминала сохранены.");
    public static string AgentTrayTitle => L("Oylik agent", "Oylik агент", "Oylik агент");
    public static string AgentStarting => L("Ishga tushmoqda…", "Ишга тушмоқда…", "Запускается…");
    public static string AgentTerminalOff => L("Terminal: o'chiq", "Терминал: ўчиқ", "Терминал: выключен");
    public static string AgentTerminalNotFound => L("Terminal: topilmadi", "Терминал: топилмади", "Терминал: не найден");
    public static string AgentServerNotConfigured => L("Server: ulanmagan — agentni serverga ulang (Sozlamalar…)", "Сервер: уланмаган — агентни серверга уланг (Созламалар…)", "Сервер: не подключён — подключите агент к серверу (Настройки…)");
    public static string AgentAlreadyRunning => L("Oylik agent bu kompyuterda allaqachon ishlayapti (soat yonidagi ^ belgisi).", "Oylik агент бу компьютерда аллақачон ишлаяпти (соат ёнидаги ^ белгиси).", "Агент Oylik уже работает на этом компьютере (значок ^ рядом с часами).");
    public static string AgentStandaloneRunningInstall => F($"Oylik agent hozir oddiy dastur sifatida ishlayapti (soat yonidagi ^ belgisi) — xizmat o'rnatilsa ikkinchi agent bo'lardi. Avval uni yoping: belgida o'ng tugma → «{AgentMenuExit}», so'ng buyruqni qaytaring.", $"Oylik агент ҳозир оддий дастур сифатида ишлаяпти (соат ёнидаги ^ белгиси) — хизмат ўрнатилса иккинчи агент бўларди. Аввал уни ёпинг: белгида ўнг тугма → «{AgentMenuExit}», сўнг буйруқни қайтаринг.", $"Агент Oylik сейчас работает как обычная программа (значок ^ рядом с часами) — служба стала бы вторым агентом. Сначала закройте его: правая кнопка на значке → «{AgentMenuExit}», затем повторите команду.");
    public static string AgentServerError => L("Server: xato", "Сервер: хато", "Сервер: ошибка");
    public static string AgentServerNotSynced => L("Server: hali sinxronlanmagan", "Сервер: ҳали синхронланмаган", "Сервер: ещё не синхронизирован");
    public static string AgentRealtimeOn => L("🟢 tezkor", "🟢 тезкор", "🟢 мгновенно");
    public static string AgentRealtimePolling => L("🟡 davriy", "🟡 даврий", "🟡 периодически");
    public static string AgentRealtimeOffline => L("🔴 oflayn", "🔴 офлайн", "🔴 офлайн");
    public static string AgentMenuStatus => L("Holat", "Ҳолат", "Состояние");
    public static string AgentMenuLogs => L("Loglarni ochish", "Логларни очиш", "Открыть логи");
    public static string AgentMenuExit => L("Chiqish (agentni to'xtatish)", "Чиқиш (агентни тўхтатиш)", "Выход (остановить агент)");
    public static string AgentMenuExitTray => L("Trayni yopish (xizmat ishlayveradi)", "Трайни ёпиш (хизмат ишлайверади)", "Закрыть значок (служба продолжит работу)");
    public static string AgentServiceUnreachable => L("Xizmat javob bermayapti — «Oylik Agent» Windows xizmati to'xtagan bo'lishi mumkin.", "Хизмат жавоб бермаяпти — «Oylik Agent» Windows хизмати тўхтаган бўлиши мумкин.", "Служба не отвечает — возможно, служба Windows «Oylik Agent» остановлена.");
    public static string AgentServiceMode => L("Xizmat rejimi", "Хизмат режими", "Режим службы");
    public static string AgentStatusClose => L("Yopish", "Ёпиш", "Закрыть");
    public static string AgentMenuSettings => L("Sozlamalar…", "Созламалар…", "Настройки…");
    public static string AgentSettingsTitle => L("Oylik agent — sozlamalar", "Oylik агент — созламалар", "Oylik агент — настройки");
    public static string AgentSettingsLoading => L("Yuklanmoqda…", "Юкланмоқда…", "Загрузка…");
    public static string AgentTabServer => L("Server", "Сервер", "Сервер");
    public static string AgentTabTerminal => L("Terminal", "Терминал", "Терминал");
    public static string AgentSettingsServerSection => L("Server: mavjud o'rnatmaga ulanish", "Сервер: мавжуд ўрнатмага уланиш", "Сервер: подключение к существующей установке");
    public static string AgentSettingsServerHint => L("Asosiy kompyuterda Oylik → Sozlamalar → «Ulanish kodi» → «Agent uchun kod»ni bosing. Server manzili, u yerdagi Kompyuter ID va kodni shu yerga kiriting. Bu kompyuter o'z kalitini oladi; xodimlar va davomat umumiy bo'ladi.", "Асосий компьютерда Oylik → Созламалар → «Уланиш коди» → «Агент учун код»ни босинг. Сервер манзили, у ердаги Компьютер ID ва кодни шу ерга киритинг. Бу компьютер ўз калитини олади; ходимлар ва давомат умумий бўлади.", "На основном компьютере откройте Oylik → Настройки → «Код подключения» → «Код для агента». Введите здесь адрес сервера, ID компьютера оттуда и код. Этот компьютер получит свой ключ; сотрудники и посещаемость будут общими.");
    public static string AgentServerNotJoined => L("Ulanmagan — server manzili, asosiy kompyuter ID va kodni kiriting.", "Уланмаган — сервер манзили, асосий компьютер ID ва кодни киритинг.", "Не подключено — введите адрес сервера, ID основного компьютера и код.");
    public static string AgentApiKeyUnreadable => L("Server kaliti shu kompyuterda ochilmadi (agent.secrets boshqa kompyuterdan ko'chirilgan) — qaytadan ulaning.", "Сервер калити шу компьютерда очилмади (agent.secrets бошқа компьютердан кўчирилган) — қайтадан уланинг.", "Ключ сервера не удалось открыть на этом компьютере (agent.secrets скопирован с другого компьютера) — подключитесь заново.");
    public static string AgentJoinCodeHint => L("6 xonali kod, 10 daqiqa amal qiladi, bir martalik", "6 хонали код, 10 дақиқа амал қилади, бир марталик", "6-значный код, действует 10 минут, одноразовый");
    public static string AgentJoining => L("Ulanmoqda…", "Уланмоқда…", "Подключение…");
    public static string AgentServerUrlsHint => L("Server manzili o'zgargan bo'lsa (tarmoq manzili yoki domen) — yangi manzilni kiritib «Manzillarni saqlash»ni bosing: kalit o'sha qoladi, yangi ulanish kodi kerak emas.", "Сервер манзили ўзгарган бўлса (тармоқ манзили ёки домен) — янги манзилни киритиб «Манзилларни сақлаш»ни босинг: калит ўша қолади, янги уланиш коди керак эмас.", "Если адрес сервера изменился (сетевой адрес или домен) — введите новый адрес и нажмите «Сохранить адреса»: ключ остаётся, новый код подключения не нужен.");
    public static string AgentServerUrlsChecking => L("Manzil tekshirilmoqda…", "Манзил текширилмоқда…", "Проверка адреса…");
    public static string AgentServerUrlsSaved => L("Manzillar saqlandi — agent yangi manzil bilan ishlayapti.", "Манзиллар сақланди — агент янги манзил билан ишлаяпти.", "Адреса сохранены — агент работает с новым адресом.");
    public static string AgentTwoServers => L("Lokal va global manzil boshqa-boshqa serverga tegishli — saqlanmadi. Ikkalasi bitta server bo'lishi kerak.", "Локал ва глобал манзил бошқа-бошқа серверга тегишли — сақланмади. Иккаласи битта сервер бўлиши керак.", "Локальный и глобальный адреса принадлежат разным серверам — не сохранено. Оба должны вести на один сервер.");
    public static string AgentServerIdMissing => L("Bu manzildagi server o'z kimligini qaytarmadi — eslab qolingan server bilan mos emas. Serverni yangilang yoki manzilni tekshiring.", "Бу манзилдаги сервер ўз кимлигини қайтармади — эслаб қолинган сервер билан мос эмас. Серверни янгиланг ёки манзилни текширинг.", "Сервер по этому адресу не вернул свой идентификатор — не совпадает с запомненным сервером. Обновите сервер или проверьте адрес.");
    public static string AgentSwitchServerConfirm => L("Shu serverga o'tilsinmi? Ulanish kaliti bekor bo'ladi — qaytadan ulanish (ulanish kodi) kerak.", "Шу серверга ўтилсинми? Уланиш калити бекор бўлади — қайтадан уланиш (уланиш коди) керак.", "Перейти на этот сервер? Ключ подключения будет отменён — понадобится подключиться заново (код подключения).");
    public static string AgentServerSwitched => L("Boshqa serverga o'tildi — ulanish kaliti bekor qilindi. Asosiy kompyuterdan yangi ulanish kodi oling va qaytadan ulaning.", "Бошқа серверга ўтилди — уланиш калити бекор қилинди. Асосий компьютердан янги уланиш коди олинг ва қайтадан уланинг.", "Выполнен переход на другой сервер — ключ подключения отменён. Получите новый код подключения на основном компьютере и подключитесь заново.");
    public static string AgentServerUrlsSavedNot => L("Saqlanmadi — manzillar o'zgarmadi.", "Сақланмади — манзиллар ўзгармади.", "Не сохранено — адреса не изменились.");
    public static string AgentServerUrlsNotJoined => L("Avval ulaning — manzilni faqat ulangan agentda to'g'rilash mumkin.", "Аввал уланинг — манзилни фақат уланган агентда тўғрилаш мумкин.", "Сначала подключитесь — адрес можно исправить только у подключённого агента.");
    public static string AgentTerminalPasswordKept => L("Saqlangan parol o'zgarmaydi (bo'sh qoldirilsa)", "Сақланган парол ўзгармайди (бўш қолдирилса)", "Сохранённый пароль не меняется (если оставить пустым)");
    public static string AgentTerminalBusy => L("Terminal bilan bog'lanilmoqda…", "Терминал билан боғланилмоқда…", "Связь с терминалом…");
    public static string AgentSettingsSaved => L("Saqlandi — agent yangi sozlama bilan ishlayapti.", "Сақланди — агент янги созлама билан ишлаяпти.", "Сохранено — агент работает с новыми настройками.");
    public static string AgentNoEmployeesWarning => L("Bu o'rnatmada xodim yo'q — Kompyuter ID to'g'rimi? Terminaldan xodim va voqea importi «Davom et» bosilguncha boshlanmaydi.", "Бу ўрнатмада ходим йўқ — Компьютер ID тўғрими? Терминалдан ходим ва воқеа импорти «Давом эт» босилгунча бошланмайди.", "В этой установке нет сотрудников — верен ли ID компьютера? Импорт сотрудников и событий с терминала не начнётся, пока не нажато «Продолжить».");
    public static string AgentContinueImport => L("Davom et", "Давом эт", "Продолжить");
    public static string AgentImportContinued => L("Import davom etadi — agent terminaldagi xodim va voqealarni shu o'rnatmaga yozadi.", "Импорт давом этади — агент терминалдаги ходим ва воқеаларни шу ўрнатмага ёзади.", "Импорт продолжается — агент запишет сотрудников и события с терминала в эту установку.");
    public static string AgentTerminalsSection => L("Terminallar", "Терминаллар", "Терминалы");
    public static string AgentTerminalsHint => L("Bir agentga bir nechta terminal qo'shiladi; har birining nomi (eshik), manzili, paroli va rejimi bo'ladi. Hozircha agent ro'yxatdagi birinchi yoqilgan terminal bilan ishlaydi, qolganlari «kutilmoqda».", "Бир агентга бир нечта терминал қўшилади; ҳар бирининг номи (эшик), манзили, пароли ва режими бўлади. Ҳозирча агент рўйхатдаги биринчи ёқилган терминал билан ишлайди, қолганлари «кутилмоқда».", "К одному агенту добавляется несколько терминалов; у каждого — имя (дверь), адрес, пароль и режим. Пока агент работает с первым включённым терминалом в списке, остальные «ожидают».");
    public static string AgentTerminalsEmpty => L("Hali terminal yo'q — manzil va parolni kiritib «Saqlash»ni bosing.", "Ҳали терминал йўқ — манзил ва паролни киритиб «Сақлаш»ни босинг.", "Терминалов пока нет — введите адрес и пароль и нажмите «Сохранить».");
    public static string AgentTerminalAdd => L("Qo'shish", "Қўшиш", "Добавить");
    public static string AgentTerminalEdit => L("Tahrirlash", "Таҳрирлаш", "Изменить");
    public static string AgentTerminalDelete => L("O'chirish", "Ўчириш", "Удалить");
    public static string AgentTerminalCancel => L("Bekor", "Бекор", "Отмена");
    public static string AgentTerminalRemoved => L("Terminal ro'yxatdan o'chirildi.", "Терминал рўйхатдан ўчирилди.", "Терминал удалён из списка.");
    public static string AgentTerminalNewTitle => L("Yangi terminal", "Янги терминал", "Новый терминал");
    public static string AgentTerminalNameLabel => L("Eshik nomi (masalan «Asosiy», «Garaj»; bo'sh — «Terminal N»)", "Эшик номи (масалан «Асосий», «Гараж»; бўш — «Терминал N»)", "Имя двери (например «Главная», «Гараж»; пусто — «Terminal N»)");
    public static string AgentTerminalModeLabel => L("Rejim", "Режим", "Режим");
    public static string AgentModeButton => L("Tugma bilan — xodim Kelish/Ketish tugmasini bosadi", "Тугма билан — ходим Келиш/Кетиш тугмасини босади", "С кнопкой — сотрудник нажимает Приход/Уход");
    public static string AgentModeAuto => L("Avtomatik — oxirgi holatiga qarab", "Автоматик — охирги ҳолатига қараб", "Автоматический — по последнему состоянию");
    public static string AgentModeIn => L("Faqat kirish", "Фақат кириш", "Только вход");
    public static string AgentModeOut => L("Faqat chiqish", "Фақат чиқиш", "Только выход");
    public static string AgentModeButtonShort => L("Tugma bilan", "Тугма билан", "С кнопкой");
    public static string AgentModeAutoShort => L("Avtomatik", "Автоматик", "Автоматический");
    public static string AgentTerminalStateActive => L("faol", "фаол", "активен");
    public static string AgentTerminalStateWaiting => L("kutilmoqda", "кутилмоқда", "ожидает");
    public static string AgentTerminalStateOff => L("o'chiq", "ўчиқ", "выключен");
    public static string AgentTerminalNoPassword => L("parol kiritilmagan", "парол киритилмаган", "пароль не введён");
    public static string AgentTerminalSerialUnknown => L("seriya birinchi ulanishda aniqlanadi", "серия биринчи уланишда аниқланади", "серийный номер определится при первом подключении");
    public static string AgentNavActions => L("Terminal amallari", "Терминал амаллари", "Действия с терминалом");
    public static string AgentNavJournal => L("Jurnal", "Журнал", "Журнал");
    public static string AgentNavLanguage => L("Til", "Тил", "Язык");
    public static string AgentActionsHint => L("Buyruqlar faol terminalga (ro'yxatdagi birinchi yoqilgan) agent orqali bajariladi; natija pastda ko'rinadi.", "Буйруқлар фаол терминалга (рўйхатдаги биринчи ёқилган) агент орқали бажарилади; натижа пастда кўринади.", "Команды выполняются агентом на активном терминале (первый включённый в списке); результат показан ниже.");
    public static string AgentActionEmployee => L("Xodim", "Ходим", "Сотрудник");
    public static string AgentActionCapture => L("Yuz olish", "Юз олиш", "Снять лицо");
    public static string AgentActionCaptureHint => L("Xodim terminal kamerasiga qarab tursin (~30 soniya); olingan yuz terminalga va serverga yoziladi.", "Ходим терминал камерасига қараб турсин (~30 сония); олинган юз терминалга ва серверга ёзилади.", "Сотрудник должен смотреть в камеру терминала (~30 секунд); снятое лицо записывается в терминал и на сервер.");
    public static string AgentActionPushAll => L("Xodimlarni qayta yozish", "Ходимларни қайта ёзиш", "Записать сотрудников заново");
    public static string AgentActionPushAllHint => L("Barcha faol xodimlar (va serverdagi yuzlari) terminalga qaytadan yoziladi.", "Барча фаол ходимлар (ва сервердаги юзлари) терминалга қайтадан ёзилади.", "Все активные сотрудники (и их лица с сервера) записываются в терминал заново.");
    public static string AgentActionWipe => L("Terminalni tozalash", "Терминални тозалаш", "Очистить терминал");
    public static string AgentActionWipeHint => L("Terminaldagi barcha xodim va yuzlar o'chiriladi; keyingi tick'da faol xodimlar qaytadan yoziladi.", "Терминалдаги барча ходим ва юзлар ўчирилади; кейинги тикда фаол ходимлар қайтадан ёзилади.", "Удаляются все сотрудники и лица на терминале; в следующем цикле активные сотрудники записываются заново.");
    public static string AgentActionWipeConfirm => L("Terminaldagi BARCHA xodim va yuzlar o'chiriladi (serverdagi xodimlar qoladi, keyin qaytadan yoziladi). Davom etilsinmi?", "Терминалдаги БАРЧА ходим ва юзлар ўчирилади (сервердаги ходимлар қолади, кейин қайтадан ёзилади). Давом этилсинми?", "Будут удалены ВСЕ сотрудники и лица на терминале (сотрудники на сервере останутся, затем будут записаны заново). Продолжить?");
    public static string AgentActionQueued => L("Buyruq navbatga qo'yildi — agent bajarmoqda…", "Буйруқ навбатга қўйилди — агент бажармоқда…", "Команда поставлена в очередь — агент выполняет…");
    public static string AgentActionDone => L("Bajarildi.", "Бажарилди.", "Выполнено.");
    public static string AgentActionTimeout => L("Agent javob bermadi (vaqt tugadi) — agent ishlayotganini va terminal ulanganini tekshiring.", "Агент жавоб бермади (вақт тугади) — агент ишлаётганини ва терминал уланганини текширинг.", "Агент не ответил (время истекло) — проверьте, что агент работает и терминал подключён.");
    public static string AgentActionNoEmployees => L("Xodimlar ro'yxati bo'sh — avval serverga ulaning.", "Ходимлар рўйхати бўш — аввал серверга уланинг.", "Список сотрудников пуст — сначала подключитесь к серверу.");
    public static string AgentActionNoTerminal => L("Yoqilgan terminal yo'q — «Terminallar» bo'limida qo'shing.", "Ёқилган терминал йўқ — «Терминаллар» бўлимида қўшинг.", "Нет включённого терминала — добавьте в разделе «Терминалы».");
    public static string AgentJournalHint => L("Agentning oxirgi yozuvlari (log fayli) va buyruqlar natijasi.", "Агентнинг охирги ёзувлари (лог файли) ва буйруқлар натижаси.", "Последние записи агента (файл журнала) и результаты команд.");
    public static string AgentJournalRefresh => L("Yangilash", "Янгилаш", "Обновить");
    public static string AgentJournalOpenFolder => L("Log papkasini ochish", "Лог папкасини очиш", "Открыть папку журнала");
    public static string AgentJournalEmpty => L("Hali yozuv yo'q.", "Ҳали ёзув йўқ.", "Записей пока нет.");
    public static string AgentJournalCommands => L("Oxirgi buyruqlar", "Охирги буйруқлар", "Последние команды");
    public static string AgentJournalLog => L("Log fayli", "Лог файли", "Файл журнала");
    public static string AgentLanguageHint => L("Tray va bu oyna tili. Dasturning (desktop) tili alohida tanlanadi.", "Трей ва бу ойна тили. Дастурнинг (десктоп) тили алоҳида танланади.", "Язык значка и этого окна. Язык программы на компьютере выбирается отдельно.");
    public static string AgentCommandPending => L("navbatda", "навбатда", "в очереди");
    public static string AgentCommandDone => L("bajarildi", "бажарилди", "выполнено");
    public static string AgentCommandFailed => L("xato", "хато", "ошибка");
    public static string AgentCmdCaptureFace => L("Yuz olish", "Юз олиш", "Снять лицо");
    public static string AgentCmdUploadFace => L("Yuz yuklash", "Юз юклаш", "Загрузить лицо");
    public static string AgentCmdDeleteUser => L("Xodimni o'chirish", "Ходимни ўчириш", "Удалить сотрудника");
    public static string AgentCmdPushAll => L("Hammasini yozish", "Ҳаммасини ёзиш", "Записать всех");
    public static string AgentCmdSetMode => L("Rejim", "Режим", "Режим");
    public static string AgentCmdWipeUsers => L("Hammasini o'chirish", "Ҳаммасини ўчириш", "Удалить всех");
    public static string AgentActionFixClock => L("Soatni tuzatish", "Соатни тузатиш", "Исправить часы");
    public static string AgentActionFixClockHint => L("Terminal soatiga agent (server bilan sinxron) vaqti yoziladi. agent.json da «autoClockFix»: true bo'lsa farq 2 daqiqadan oshganda agent o'zi tuzatadi (kuniga bir marta).", "Терминал соатига агент (сервер билан синхрон) вақти ёзилади. agent.json да «autoClockFix»: true бўлса фарқ 2 дақиқадан ошганда агент ўзи тузатади (кунига бир марта).", "В часы терминала записывается время агента (синхронизированное с сервером). При «autoClockFix»: true в agent.json агент сам исправляет расхождение больше 2 минут (раз в день).");
    public static string AgentActionClockBusy => L("Terminal soati tekshirilmoqda…", "Терминал соати текширилмоқда…", "Проверка часов терминала…");
    public static string AgentInitialLookBackLabel => L("Dastlabki import: oxirgi necha kun (0–30; 0 — faqat hozirdan)", "Дастлабки импорт: охирги неча кун (0–30; 0 — фақат ҳозирдан)", "Первичный импорт: за сколько дней (0–30; 0 — только с этого момента)");
    public static string AgentInitialLookBackHint => L("Kursori yo'q terminal uchun (yangi terminal yoki agent bazasi yangidan yaratilganda) terminal tarixidan shuncha kun orqaga voqealar olinadi. 0 — eski voqealar olinmaydi, davomat faqat hozirdan yoziladi. Qiymat agent.json da (initialLookBackDays) — baza yo'qolsa ham saqlanadi.", "Курсори йўқ терминал учун (янги терминал ёки агент базаси янгидан яратилганда) терминал тарихидан шунча кун орқага воқеалар олинади. 0 — эски воқеалар олинмайди, давомат фақат ҳозирдан ёзилади. Қиймат agent.json да (initialLookBackDays) — база йўқолса ҳам сақланади.", "Для терминала без курсора (новый терминал или заново созданная база агента) события берутся из истории терминала за столько дней назад. 0 — старые события не берутся, посещаемость пишется только с этого момента. Значение хранится в agent.json (initialLookBackDays) — сохраняется и при потере базы.");
    public static string AgentInitialLookBackInvalid => L("Dastlabki import kunlari 0 dan 30 gacha bo'lsin.", "Дастлабки импорт кунлари 0 дан 30 гача бўлсин.", "Дни первичного импорта — от 0 до 30.");
    public static string AgentSwitchInstallationWarning => L("Boshqa o'rnatmaga o'tish: oldingi tanishlar qayta yuborilmaydi. Terminal kursorlari saqlanadi, xodimlar yangi o'rnatmadan qayta olinadi, hali jo'natilmagan tanishlar yangi o'rnatmaga yuboriladi.", "Бошқа ўрнатмага ўтиш: олдинги танишлар қайта юборилмайди. Терминал курсорлари сақланади, ходимлар янги ўрнатмадан қайта олинади, ҳали жўнатилмаган танишлар янги ўрнатмага юборилади.", "Переход на другую установку: прежние отметки повторно не отправляются. Курсоры терминалов сохраняются, сотрудники загружаются заново из новой установки, ещё не отправленные отметки уйдут в новую установку.");
    public static string AgentJoinCheckConfirm => L("Shu o'rnatmaga ulanilsinmi?", "Шу ўрнатмага уланилсинми?", "Подключиться к этой установке?");
    public static string AgentJoinCheckAllMatch => L("Terminal foydalanuvchilari tabel va ism bo'yicha mos keladi.", "Терминал фойдаланувчилари табел ва исм бўйича мос келади.", "Пользователи терминалов совпадают по табельному номеру и имени.");
    public static string AgentJoinBlockedEmpty => L("Bu o'rnatmada xodim yo'q, terminallarda esa foydalanuvchilar bor — ulanish to'xtatildi, sozlama o'zgarmadi. Kompyuter ID ni tekshiring yoki avval xodimlarni kompyuterda kiriting, so'ng yangi kod bilan qayta ulaning.", "Бу ўрнатмада ходим йўқ, терминалларда эса фойдаланувчилар бор — уланиш тўхтатилди, созлама ўзгармади. Компьютер ID ни текширинг ёки аввал ходимларни компьютерда киритинг, сўнг янги код билан қайта уланинг.", "В этой установке нет сотрудников, а на терминалах есть пользователи — подключение остановлено, настройки не изменены. Проверьте ID компьютера или сначала внесите сотрудников на компьютере, затем подключитесь заново с новым кодом.");
    public static string AgentJoinCancelled => L("Ulanish bekor qilindi — sozlama o'zgarmadi. Qayta ulanish uchun yangi kod kerak.", "Уланиш бекор қилинди — созлама ўзгармади. Қайта уланиш учун янги код керак.", "Подключение отменено — настройки не изменены. Для повторного подключения нужен новый код.");
    public static string AgentJoinKindMismatch => L("Bu kod kompyuter uchun yaratilgan. Asosiy kompyuterda «Agent uchun kod» bilan yangi kod yarating.", "Бу код компьютер учун яратилган. Асосий компьютерда «Агент учун код» билан янги код яратинг.", "Этот код создан для компьютера. Создайте новый код кнопкой «Код для агента» на основном компьютере.");

    // ---- parametrli ----
    public static string AgentTerminalConnected(DateTimeOffset at) => F($"Terminal: ulangan · oxirgi {at.ToLocalTime():HH:mm}", $"Терминал: уланган · охирги {at.ToLocalTime():HH:mm}", $"Терминал: подключён · последний {at.ToLocalTime():HH:mm}");
    public static string AgentTerminalLost(DateTimeOffset last) => F($"Terminal: topilmadi · oxirgi {last.ToLocalTime():HH:mm}", $"Терминал: топилмади · охирги {last.ToLocalTime():HH:mm}", $"Терминал: не найден · последний {last.ToLocalTime():HH:mm}");
    public static string AgentServerFailed(DateTimeOffset failedAt) => F($"Server: xato · oxirgi {failedAt.ToLocalTime():HH:mm}", $"Сервер: хато · охирги {failedAt.ToLocalTime():HH:mm}", $"Сервер: ошибка · последняя {failedAt.ToLocalTime():HH:mm}");
    public static string AgentServerSynced(DateTimeOffset at) => F($"Server: sinxron · oxirgi {at.ToLocalTime():HH:mm}", $"Сервер: синхрон · охирги {at.ToLocalTime():HH:mm}", $"Сервер: синхронизирован · последняя {at.ToLocalTime():HH:mm}");
    public static string AgentEventsToday(int count) => F($"Bugun: {count} ta voqea", $"Бугун: {count} та воқеа", $"Сегодня: событий {count}");
    public static string AgentLastError(string error) => F($"Xato: {error}", $"Хато: {error}", $"Ошибка: {error}");
    public static string AgentServerJoined(string installationId) => F($"Ulangan · Kompyuter ID: {installationId}", $"Уланган · Компьютер ID: {installationId}", $"Подключено · ID компьютера: {installationId}");
    public static string AgentLocalUrlFound(string url) => F($"Lokal manzil topildi va saqlandi: {url}", $"Локал манзил топилди ва сақланди: {url}", $"Локальный адрес найден и сохранён: {url}");
    public static string AgentTerminalDeleteConfirm(string name) => F($"«{name}» terminali ro'yxatdan o'chirilsinmi? Paroli ham o'chadi; davomat voqealari serverda qoladi.", $"«{name}» терминали рўйхатдан ўчирилсинми? Пароли ҳам ўчади; давомат воқеалари серверда қолади.", $"Удалить терминал «{name}» из списка? Пароль тоже удалится; события посещаемости останутся на сервере.");
    public static string AgentTerminalEditTitle(string name) => F($"Tahrirlash: {name}", $"Таҳрирлаш: {name}", $"Изменение: {name}");
    public static string AgentConfigFileHint(string path) => F($"Sozlamalar faylda: {path} — qo'lda tahrirlash mumkin, 1 soniyada qo'llanadi.", $"Созламалар файлда: {path} — қўлда таҳрирлаш мумкин, 1 сонияда қўлланади.", $"Настройки в файле: {path} — можно править вручную, применяется за 1 секунду.");
    public static string AgentConfigError(string error) => F($"Sozlama fayli xato: {error} — oxirgi to'g'ri sozlama ko'rsatilmoqda.", $"Созлама файли хато: {error} — охирги тўғри созлама кўрсатилмоқда.", $"Ошибка файла настроек: {error} — показана последняя верная настройка.");
    public static string JoinedInstallation => L("Ulandi.", "Уланди.", "Подключено.");
    public static string ServerUnreachable(string error) => F($"Serverga ulanib bo'lmadi: {error}", $"Серверга уланиб бўлмади: {error}", $"Не удалось подключиться к серверу: {error}");
    public static string TerminalTestOk(string model, string fw) => F($"Ulandi: {model} (proshivka {fw}).", $"Уланди: {model} (прошивка {fw}).", $"Подключено: {model} (прошивка {fw}).");
    public static string AgentActionFailed(string error) => F($"Bajarilmadi: {error}", $"Бажарилмади: {error}", $"Не выполнено: {error}");
    public static string AgentTerminalsLine(int online, int total) => F($"Terminallar: {online}/{total} ulangan", $"Терминаллар: {online}/{total} уланган", $"Терминалы: подключено {online}/{total}");
    public static string AgentActionClockFixed(int before, int after) => F($"Soat tuzatildi: farq {before:+#;-#;0} s → {after:+#;-#;0} s.", $"Соат тузатилди: фарқ {before:+#;-#;0} с → {after:+#;-#;0} с.", $"Часы исправлены: расхождение {before:+#;-#;0} с → {after:+#;-#;0} с.");
    public static string AgentJoinCheckEmployees(int count) => F($"Yangi o'rnatmada faol xodimlar: {count}.", $"Янги ўрнатмада фаол ходимлар: {count}.", $"Активных сотрудников в новой установке: {count}.");
    public static string AgentJoinCheckMismatches(int count) => F($"Mos kelmaganlar ({count}):", $"Мос келмаганлар ({count}):", $"Несовпадения ({count}):");
    public static string AgentJoinCheckNameDiffers(string tabel, string terminalName, string serverName) => F($"tabel {tabel}: terminalda «{terminalName}», o'rnatmada «{serverName}»", $"табел {tabel}: терминалда «{terminalName}», ўрнатмада «{serverName}»", $"табель {tabel}: на терминале «{terminalName}», в установке «{serverName}»");
    public static string AgentJoinCheckTabelMissing(string tabel, string terminalName) => F($"tabel {tabel} («{terminalName}») — o'rnatmada yo'q", $"табел {tabel} («{terminalName}») — ўрнатмада йўқ", $"табель {tabel} («{terminalName}») — нет в установке");
    public static string AgentJoinCheckMore(int count) => F($"… yana {count} ta", $"… яна {count} та", $"… ещё {count}");
    public static string AgentJoinCheckUnchecked(string terminal, string error) => F($"Terminal «{terminal}» tekshirilmadi: {error}", $"Терминал «{terminal}» текширилмади: {error}", $"Терминал «{terminal}» не проверен: {error}");

    // ---- tarkibli ----
    public static string AgentTerminalLine(AgentStatus s) =>
        !s.TerminalEnabled ? AgentTerminalOff
        : s.TerminalsTotal > 1 ? AgentTerminalsLine(s.TerminalsOnline, s.TerminalsTotal)
        : s.TerminalConnected && s.LastPollAt is { } at ? AgentTerminalConnected(at)
        : s.LastPollAt is { } last ? AgentTerminalLost(last)
        : AgentTerminalNotFound;

    public static string AgentServerLine(AgentStatus s) =>
        !s.ServerConfigured ? AgentServerNotConfigured
        : s.SyncError is not null ? (s.LastSyncAt is { } failedAt ? AgentServerFailed(failedAt) : AgentServerError)
        : s.LastSyncAt is { } at ? AgentServerSynced(at)
        : AgentServerNotSynced;

    /// <summary>Tray server qatoriga qo'shimcha — real-time holati (server sozlanmagan bo'lsa — bo'sh).</summary>
    public static string AgentRealtimeLine(AgentStatus s) => SyncIndicatorOf(s) switch
    {
        SyncIndicator.Realtime => AgentRealtimeOn,
        SyncIndicator.Polling => AgentRealtimePolling,
        SyncIndicator.Offline => AgentRealtimeOffline,
        _ => "",
    };

    public static SyncIndicator SyncIndicatorOf(AgentStatus s) =>
        SyncIndicators.Of(s.ServerConfigured, s.SyncError is null && s.LastSyncAt is not null, s.Realtime);

    /// <summary>Rejim nomi (combobox) — agent.json kodi bilan bir xil tartib (<see cref="TerminalModes.All"/>).</summary>
    public static string AgentTerminalModeName(TerminalMode mode) => mode switch
    {
        TerminalMode.Button => AgentModeButton,
        TerminalMode.Auto => AgentModeAuto,
        TerminalMode.In => AgentModeIn,
        TerminalMode.Out => AgentModeOut,
        _ => TerminalModes.Code(mode),
    };

    /// <summary>Til nomi — har tilda o'z yozuvida (tanlovda).</summary>
    public static string AgentLanguageName(AgentLanguage language) => language switch
    {
        AgentLanguage.UzCyrl => "Ўзбек (кирилл)",
        AgentLanguage.Ru => "Русский",
        _ => "O'zbek (lotin)",
    };

    /// <summary>Buyruq nomi (jurnal).</summary>
    public static string AgentCommandName(Oylik.Contracts.TerminalCommandType type) => type switch
    {
        Oylik.Contracts.TerminalCommandType.CaptureFace => AgentCmdCaptureFace,
        Oylik.Contracts.TerminalCommandType.UploadFace => AgentCmdUploadFace,
        Oylik.Contracts.TerminalCommandType.DeleteUser => AgentCmdDeleteUser,
        Oylik.Contracts.TerminalCommandType.PushAll => AgentCmdPushAll,
        Oylik.Contracts.TerminalCommandType.SetMode => AgentCmdSetMode,
        Oylik.Contracts.TerminalCommandType.WipeUsers => AgentCmdWipeUsers,
        _ => type.ToString(),
    };

    /// <summary>Rejim qisqa nomi (ro'yxat qatori).</summary>
    public static string AgentTerminalModeShort(TerminalMode mode) => mode switch
    {
        TerminalMode.Button => AgentModeButtonShort,
        TerminalMode.Auto => AgentModeAutoShort,
        TerminalMode.In => AgentModeIn,
        TerminalMode.Out => AgentModeOut,
        _ => TerminalModes.Code(mode),
    };
}
