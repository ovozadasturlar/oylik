# Reja: server-markaziy ma'lumot — desktop yupqa klient (Bosqich 7)

Mijoz talabi (2026-12-05, so'zma-so'z, oy'ga va vs'ga): «Desktopda hech narsa saqlanmaydi, ma'lumotlarni faqat serverdan
olib keladi va serverga jo'natadi. Hamma ma'lumot birgina serverda — Postgres bazasida: pul ham, davomat ham. Oylik.exe ga
HECH QANDAY baza biriktirilmaydi, vaqtinchalik kesh uchun ham. AppData'da faqat server manzili va shunga o'xshash dastur
sozlamalari. Bir rol bilan istalgan qurilmada ochilsa bir xil ma'lumot ko'rinsin. Bugungi holat (noutbukda bir ma'lumot,
asosiy kompyuterda boshqa) qabul qilib bo'lmaydi.»

Sabab: 05.12 da mijozda ikki desktop ikki xil ko'rinish berdi — oylik (oylar, kunlar, avanslar, qarz, jadvallar, siyosat,
rollar/PIN) har desktopning **lokal** `oylik.db` sida edi, server faqat xodim/davomat/qurilma/yuzni tashirdi (TZ 6).

## 1. Maqsad holat

| Qism | Hozir | Bo'ladi |
|---|---|---|
| Server PG | Installations, ApiKeys, JoinCodes, PairingCodes, Devices, Employees, Events, EmployeeFaces, TerminalStatuses, TerminalCommands, Counters, ServerIdentities | + **Periods, Lines, Advances, Schedules, ScheduleAssignments, ScheduleOverrides, ExcusedDays, Branches, Policy (siyosat), Users/Roles (hisoblar), Sessions, Audit, Terminals, TerminalTaps** — hamma ma'lumot shu yerda |
| Hisob qoidalari (TZ 4) | desktopda (Oylik.Core) | **serverda** (Oylik.Core serverga ulanadi); qoidalar matni o'zgarmaydi |
| Desktop | `oylik.db` (15 jadval), sinxron nusxa | **baza va kesh yo'q**. Lokalda faqat: server manzillari (6.1 ikki manzil), UI afzalliklari (til, tema, oyna), log. Kirish — server hisobi (login + parol/PIN), sessiya tokeni xotirada |
| Kim ko'radi | lokal PIN, lokal rol | **server hisoblari va rollari** (Admin / Buxgalter / Rahbar / Qorovul): huquqni server tekshiradi, sessiyani bekor qilish, audit «kim, qayerdan, nima» |
| Telefon, agent | server API | API; telefonga pul ma'lumoti **chiqmaydi** (API darajasida, test bilan); agent — Bosqich 8 (xom tanishlar serverga) |
| Zaxira | desktop `backups\*.db` | faqat serverdagi `pg_dump` + offsite |

TZ ga ta'siri: §1 («serverda pul ma'lumoti yo'q» → «telefonda yo'q; serverda bor»), §2 (Ma'lumotlar: desktopda baza yo'q,
server PostgreSQL), §5.1 (zaxira, kirish), §5.6 (Sozlamalar: hisoblar), §6 (server — asosiy manba), §11.
**§4 qoidalari (R, A, H) o'zgarmaydi** — faqat bajarilish joyi serverga o'tadi.

## 2. Yo'l: B — to'liq yupqa klient (API). A — faqat oraliq, tavsiya etilmaydi

**B (asosiy).** Server o'sha jadvallarni o'zi boshqaradi, qoidalarni (Core) serverda bajaradi, hisoblar/rollar serverda, har
o'zgarish SignalR bilan hamma desktopga. Desktop = API klienti, HTTPS orqali ofisdan ham, tunnel orqali masofadan ham.
Foydalanuvchining «exe ga baza biriktirilmaydi», «bir rol bilan istalgan qurilmada», «hisob bir xil» talablari aynan B.
Muddat: **7–9 hafta** (parallel sessiyalar bilan; bosqichlar §4).

**A (oraliq, agar 3 haftada natija shart bo'lsa).** `OylikDbContext` SQLite o'rniga Npgsql bilan serverdagi PG'ga to'g'ridan-
to'g'ri. Bitta baza — hamma desktop bir xil ko'radi, lekin: qoidalar klientda (ikki xil versiya ikki xil hisoblaydi), har
klientda baza paroli, faqat LAN (tunnel orqali o'tmaydi), rollar lokal mantiqda, keyin B uchun qayta ish. Shuning uchun A
faqat foydalanuvchi ongli ravishda oraliq natija so'rasa — standart yo'l B.

## 3. B — tarkibi

**Server (`oy-exe`, Contracts — `oy`):**
1. Jadvallar: oylik to'plami (Periods, Lines, Advances, Schedules, Assignments, Overrides, ExcusedDays, Branches, Policy),
   hisoblar (Users: login, parol-hash/PIN-hash, rol, faol; Sessions: token-hash, qurilma nomi, muddat, bekor), Audit (kim,
   qayerdan — kompyuter nomi/IP, nima, eski→yangi, vaqt), Terminals/TerminalTaps (Bosqich 8). Vaqt ustunlari —
   `timestamptz` (UTC); mavjud `Events.OccurredAt` matn (ikki format) → migratsiya bilan `timestamptz`.
2. Endpointlar: oylar (ochish/yopish — R8 qarz zanjiri serverda; yopilgan oy **qulf**: faqat ko'rish), qatorlar (kun, oklad,
   stavka; davomatdan ko'chirish A9), avanslar, jadvallar/biriktirish/sababli kunlar, siyosat, tarmoqlar, xodimlar, davomat
   (voqea qo'shish/bekor — A11), Excel import/eksport ma'lumoti, vedomost/hisob varaqasi ma'lumoti, audit ro'yxati.
3. Kirish: `POST /api/auth/login` (installation kaliti + login + parol/PIN) → sessiya tokeni (Bearer); rol serverda har
   so'rovda; Admin hisoblarni boshqaradi, sessiyani bekor qiladi. Telefon tokeni pul endpointlariga kirolmaydi (test).
4. Bir vaqtda tahrir: har qatorda `RowVersion`; eski versiya ustiga yozish → 409 + joriy qiymat → desktop «Bu katak boshqa
   kompyuterda o'zgargan: X → Y» (jim «oxirgisi qoladi» YO'Q). Pul maydonlari tarixi — Audit (eski/yangi).
5. Jonli yangilanish: SignalR `Nudge(Payroll, periodId)`, `Nudge(Employees)`, `Nudge(Events)` → hamma desktop 1–2 s ichida.
6. Versiya kelishuvi: `GET /api/health` → `protocol`; desktop mos kelmasa — «Dastur yangilansin» (eski klient rad etiladi).
   Ikkinchi o'rnatma tasodifan yaratilmasin: serverda o'rnatma bor bo'lsa desktopning birinchi ishga tushishida standart yo'l
   «Mavjud o'rnatmaga ulanish»; «Yangi o'rnatma» faqat ogohlantirish + tasdiq.
7. Ko'chirish: `POST /api/admin/import-legacy` (Admin, bir martalik, bo'sh o'rnatmaga): desktopning eski `oylik.db` dan hamma
   jadval → server; natijada jadval bo'yicha qator sonlari va oy bo'yicha Jami/Avans/Qoldiq yig'indilari qaytariladi —
   `Oylik.exe --export-legacy <oylik.db>` bilan solishtiriladi.

**Desktop (`oy-exe`):**
8. `IPayrollService` → HTTP klient; EF/SQLite, BackupService, lokal migratsiyalar olib tashlanadi. ViewModel'lar imkon qadar
   o'zgarmaydi. AppData: `server.json` (manzillar, o'rnatma kaliti — DPAPI), `ui.json`, loglar — boshqa hech narsa.
9. Kirish oynasi (login + parol/PIN), «Server yo'q» ekrani: aniq sabab, o'zi qayta ulanadi, kiritilayotgan forma xotirada
   (diskda emas), kesh yo'q — server o'chiq bo'lsa dastur ishlamaydi (mijoz buni ongli qabul qiladi, §6.1).
10. UI tezligi: ro'yxat/oy bir so'rovda; o'zgarishlar optimistik ko'rsatilib, 409 da qaytariladi.
11. Dev vositalar: `--snapshot --seed` in-process test server bilan (video/UI tekshiruvi), `Oylik.Server.Tests` ga oylik
    endpoint testlari, Core testlari o'zgarmaydi.

**Sinov (`oy`, hammasi):**
12. **Uchdan-uchgacha mijoz topologiyasi testi:** ikki desktop + agent (soxta terminal ×2, rejimlar) + telefon → bir server;
    eski versiya bazasidan yangisiga o'tish yo'li (import-legacy) — har relizda. 05.12 dagi ikki xato shu yo'qligidan.

## 4. Bosqichlar va muddat (B)

| Bosqich | Mazmun | Kim | Muddat |
|---|---|---|---|
| B0 | TZ §1/2/3/5/6/11 yangilash; Contracts (barcha DTO, auth, protocol); sxema (timestamptz); ko'chirish va sinov rejasi | oy | 1 hafta |
| B1 | Server: jadvallar, qoidalar (Core), endpointlar, hisoblar/sessiya, audit, RowVersion, SignalR, versiya, import-legacy | oy-exe | 2–3 hafta |
| B2 | Desktop: API klient, kirish, «server yo'q», jonli yangilanish, to'qnashuv, dev vositalar | oy-exe | 2–3 hafta |
| B3 | Agent: xizmat + tray, xom tanishlar, terminallar serverda, 4 rejim (`reja-agent-kopterminal.md`) | oy-agent (parallel B1–B2) | 3–4 hafta |
| B4 | Mashq (mijoz bazasi nusxasida), uchdan-uchgacha test, hujjat, yetkazish (versiya qotirilgan, SHA256), o'tkazish | oy, vs | 1 hafta |

Jami ~7–9 hafta. Mijoz shu paytgacha bugungi tuzatilgan holatda (bitta o'rnatma B, agent B da, oylik faqat noutbukda) ishlaydi.

## 5. Xavflar

| Xavf | Chora |
|---|---|
| Server/tarmoq yo'q — desktop ishlamaydi (kesh yo'q, talab shunday) | aniq holat ekrani, o'zi qayta ulanish; mijozga shart: server doim yoqiq (UPS, avtomatik yonish) |
| Ikki buxgalter bir katakni yozadi | RowVersion + 409 xabari; audit |
| Katta o'zgarish — regressiya | Core testlari o'zgarmaydi; server endpoint testlari; uchdan-uchgacha topologiya testi; eski klient rad etiladi |
| Ko'chirishda ma'lumot yo'qolishi | import-legacy mashqi nusxada (vs), qator sonlari + pul yig'indilari taqqosi; eski exe + eski `oylik.db` saqlanadi |
| Hisoblar/parollar | hash (PBKDF2), sessiya muddati, Admin bekor qiladi; telefon/agent kalitlari pulga kirolmaydi |

## 6. Ekspluatatsiya talablari (vs — server/mijoz tajribasidan, 2026-12-05)

1. **Server mavjudligi.** Mijoz serveri kun oxirida o'chiriladi, tok va router uzilishlari bo'ladi; Docker yongandan keyin bir
   necha daqiqada ko'tariladi. Kesh yo'q → server yo'qligida Oylik ishlamaydi — **mijozga oldindan aytiladigan shart**
   (server doim yoqiq, UPS, BIOS'da tokdan keyin avtomatik yonish, Docker autostart). Desktop: «Server yo'q» holati, qayta
   ulanish, forma xotirada, lokal nusxa YO'Q.
2. **Manzil.** Desktop serverni qat'iy IP bilan emas — 6.1 (`serverId` bo'yicha LAN qidiruvi + global manzil) orqali; serverga
   DHCP rezervatsiyasi tavsiya. Konteyner portlari aniq LAN IP ga bind qilinmaydi (IP almashsa konteyner ko'tarilmaydi).
3. **Sxema versiyasi.** Migratsiyani faqat server qo'llaydi (konteyner yangilanishida), har migratsiyadan oldin avtomatik
   `pg_dump`; desktoplar protokol versiyasi bilan tekshiriladi (§3.6).
4. **Zaxira.** Mavjud backup konteyneri (pg_isready kutish bor) + offsite; offsite vositasi — o'z `client_id` (umumiy 2026 da
   o'chadi); jonli o'tkazishdan OLDIN tiklash mashqi.
5. **Ko'chirish mashqi.** import-legacy avval mijoz bazasi NUSXASIDA, vaqtinchalik PG konteynerida (vs, mijoz serverida);
   sonlar va pul yig'indilari solishtiriladi; o'tkazish paytida ikkala kompyuterda Oylik yopiq; qaytarish yo'li saqlanadi.
6. **0-qadam o'lchash** — `reja-agent-kopterminal.md` §0 (Installations, xodim/voqea, JoinCount; agent «bor N»).
7. **Masofadan ishlash** — B da tunnel orqali, hisob + sessiya bilan; A faqat ofis tarmog'ida.
8. **Yetkazish.** Versiya qotiriladi (`latest` emas), fayllar SHA256 bilan, haqiqiy ma'lumot nusxasida mashq, ochiq repoda
   mijoz nomi/IP/parol yo'q (misollar — `192.0.2.x`, `example`).
9. **A tanlansa qo'shimcha:** PG porti `0.0.0.0` + Windows Firewall faqat LAN subnet; alohida PG roli (faqat `oylik_desktop`),
   `scram-sha-256`, `pg_hba` subnet, parol DPAPI; tunnel orqali hech qachon.
