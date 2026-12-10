# Toza o'rnatish yo'riqnomasi — yangi o'rnatma, manba terminal (versiya 0.3.5)

Mijoz nomi, IP, parol, kalitlar, xodim ismlari va mijozga xos sonlar bu hujjatga yozilmaydi (misollar `192.0.2.x`, `<A>`).
Bajaruvchi — mijoz tomonidagi sessiya, har qadam foydalanuvchining aniq buyrug'i bilan; `oy` — tekshiruv. Maxfiy qiymatlar
(ro'yxat kaliti, admin paroli, terminal paroli, ulanish kodlari) faqat ekranda/foydalanuvchida — buyruq tarixiga, faylga, chatga
yozilmaydi; terminal parolini foydalanuvchi o'zi teradi.

**Qachon:** eski ma'lumot (lokal `oylik.db`, eski agent bazasi, serverdagi eski o'rnatmalar) KO'CHIRILMAYDI — foydalanuvchi qarori
(2026-12-09: eski ma'lumot sinov). Qimmatli narsa terminalning o'zida: xodim raqamlari va ismlari, yuzlar, joriy oy tanishlari.
Eski ma'lumotni ko'chirish kerak bo'lsa — `docs/otkazish-b.md` (bu hujjat emas).

**Natija:** shu serverda, SHU bazada yangi bo'sh o'rnatma; xodimlar (raqam + ism) terminaldan agent orqali, yuzlar terminalda
joyida, joriy oy tanishlari terminaldan qayta o'qiladi; okladlarni buxgalter kiritadi. Eski o'rnatmalar bazada arxiv bo'lib qoladi
(o'chirilmaydi), kalitlari bekor qilinadi.

**Nega shu bazada (bo'sh baza emas):** server identifikatori (ServerId) o'zgarmaydi — desktop/agent «boshqa server» ogohlantirishisiz
ulanadi; compose'dagi `db` xizmati, jild va zaxira sozlamasiga tegilmaydi. Migratsiyalar server yangilanishida baribir yuradi.
Sxema o'rnatmalar bo'yicha ajratilgan: terminal holati `(InstallationId, Serial)`, tanishlar `(InstallationId, TerminalSerial,
SerialNo, OccurredAt)`, voqea Id formulasida o'rnatma bor — eski o'rnatmada xuddi shu terminal seriyasi turishi yangisiga xalaqit
bermaydi.

**Paket** (`oy` yig'adi — `docs/otkazish-b.md` §4 buyruqlari; `SHA256SUMS.txt` bilan tekshiriladi): server tasviri (`docker save`),
`Oylik.exe`, `Oylik.Agent.exe`, APK v14. `Oylik.LegacyExport.exe` bu yo'lda kerak emas.

Server CLI: `docker exec <konteyner> dotnet Oylik.Server.dll admin …` (chiqishda ism yo'q — faqat Id, tabel, sonlar).

## 0. Oldindan (o'tish kunidan oldin)

1. **Mashq dev'da** (mijoz tizimida emas): mijoz bazasiga o'xshash dump + yangi server tasviri (PG17 mashqi, `docs/server-postgres.md`),
   yangi o'rnatma, eski o'rnatmada o'sha terminal seriyasi bor holat, soxta terminal (yuzli foydalanuvchilar, bitta ismsiz) bilan
   agent — 1-bo'limning 3–8 qadamlari; haqiqiy telefon APK v14 bilan qayta bog'lanadi. Natija `oy` ga.
2. **O'lchov — faqat o'qish** (mijoz serverida, foydalanuvchi buyrug'i bilan; yozuvchi SQL yo'q): `admin list` — o'rnatmalar, faol
   kalitlar, xodim/voqea soni. Joriy oyda **telefon** voqealari eski o'rnatmalarda bormi (qorovul telefonlari bilan qo'lda «Keldi /
   Ketdi»)? Bor bo'lsa — ular yangi o'rnatmaga o'tmaydi: to'xtash, foydalanuvchi qaror qiladi (terminal tanishlari terminaldan
   qayta o'qiladi, telefonnikilar — yo'q).
3. **Terminal ro'yxati** (foydalanuvchi bilan, ekrandan; hujjatga/chatga ism yozilmaydi): ismli foydalanuvchilar soni, yuzli
   foydalanuvchilar soni, o'chiriladiganlar (sinovchi, «yangi xodim» nomli bo'sh yozuvlar) raqamlari. Bular 1-bo'limdagi qabul
   sonlari — foydalanuvchi tasdiqlaydi.
4. **Eski agent qayerda** ishlayotgani (kompyuter, xizmat yoki tray, Startup) aniqlanadi; unga yetib borish yo'li (SSH yoki mijozdagi
   odam) kelishiladi.
5. **Agent kompyuteri** — terminalni KO'RADIGAN va doim yoqiq kompyuter (uyqu o'chiq). Tarmoqda simli portlar o'zaro ajratilgan
   bo'lishi mumkin — server kompyuteri terminalni ko'rmasligi mumkin. Tanlangan kompyuterdan terminal manziliga TCP tekshiruvi
   (`Test-NetConnection <terminal> -Port 80`) — `TcpTestSucceeded: True` bo'lmasa, agent u yerga qo'yilmaydi. Odatda bu eski agent
   turgan kompyuter: eski agent to'xtaydi, yangisi o'sha kompyuterga xizmat bo'lib tushadi (eski agent papkasidan foydalanilmaydi).
   Eski agentning terminal rejimi (tugma bilan / avtomatik — eski `agent.db` sozlamasida `TerminalRequireConfirm`, yangisida
   `agent.json` `mode`) va terminal ekranida Kelish/Ketish tugmalari bor-yo'qligi yozib olinadi — yangi agent shu rejimda sozlanadi.
6. **Vaqt zonasi:** har desktop va agent kompyuterida Windows vaqt zonasi = o'rnatma zonasi (server `Oylik:TimeZone`, sukut
   Asia/Tashkent).
7. **Ma'lumot papkalari:** har desktop kompyuterda Oylik ma'lumot papkasi aniqlanadi — `OYLIK_HOME` (Machine) o'rnatilgan bo'lsa o'sha,
   aks holda `%LOCALAPPDATA%\Oylik`. Agent uchun alohida neytral papka tanlanadi (masalan `<Oylik papkasi>\agent-data`) — desktop
   papkasi bilan bir xil EMAS.
8. **Dev mashqi (2026-12-09, o'tdi):** 1-bo'lim 5-qadam buyruqlari aynan — xizmat Admin (yuqori huquq) bilan o'rnatildi, tray va
   Sozlamalar konsoldagi oddiy (yuqori huquqsiz) sessiyadan: server JOIN o'tdi, `agent.json`/`agent.secrets` tray yozdi (egasi —
   konsol foydalanuvchisi), xizmat ularni o'qib serverdan xodimlarni oldi («Davom et» kutildi); jarayonlar — SYSTEM (0-sessiya) va
   foydalanuvchi (1-sessiya). Topilma: Windows Home'da `query user` yo'q (pastda muqobil).

## 1. O'tish kuni (tartib)

Bajaruvchi har qadamda ko'rsatilgan: **[SSH]** — masofadan buyruq (mijoz tomonidagi sessiya); **[ekran]** — dastur oynasida bosish
(foydalanuvchi o'zi, masofadan ekran orqali yoki joyida). Parollar va kodlarni faqat foydalanuvchi teradi.

1. **[SSH yoki ekran] Eski agentni to'xtatish — QATTIQ SHART.** Kalit bekor qilish yetmaydi: eski agent serverdan 401 olsa ham terminal bilan
   ishlashda davom etadi (keshidagi xodimlarni yozadi, nofaollarini yuzi bilan o'chiradi) — yangi agent bilan bitta terminalga ikki
   «yozuvchi». Tartib: xizmat — `sc stop OylikAgent` va `sc config OylikAgent start= disabled` (Admin); tray — tray menyusidan chiqish;
   Startup'dagi yorliq olib tashlanadi; exe boshqa nomga o'zgartiriladi (`Oylik.Agent.exe.old-<sana>`). Jarayon chiqqandan KEYIN
   agent papkasi BUTUNLAY zaxiraga (eski agentda `agent.json`/`agent.secrets` bo'lmasligi mumkin — hammasi `agent.db` va
   `-wal`/`-shm` da) — qaytarish uchun.
   **Tasdiq:** SSH bilan — jarayon yo'q, Startup'da yo'q. SSH bo'lmasa — mijozdagi odam tray'dan chiqaradi va serverda tekshiriladi:
   yangilanishdan OLDIN eski serverda agent kaliti oxirgi ko'rinishi ham, admin CLI ham yo'q — dalil terminal holati vaqti
   (`TerminalStatuses."ReportedAt"`, odatda ~1 daqiqada yangilanadi): faqat-o'qish SQL bilan 10 daqiqa o'smasligi; yangilanishdan
   keyin yana `admin list` (0.3.5: agent kaliti oxirgi ko'rinishi, faol telefonlar soni). **Tasdiqsiz keyingi qadamga o'tilmaydi;
   qattiq chegara — 5-qadamdan (yangi agent terminalga ulanishidan) oldin.**
2. **[SSH] Server yangilanadi:** `docker compose stop oylik-server` → `pg_dump` (`docs/server-postgres.md`; fayl nomi sana bilan, server
   tashqarisiga ham nusxa) → `docker load -i oylik-server-<sana>.tar` → `.env` da `OYLIK_VERSION=<sana>` → `docker compose up -d
   --no-deps oylik-server` → `GET /api/health`: `status: ok`, `version: 0.3.5`; loglarda migratsiyalar xatosiz. `db` xizmatiga,
   jildga va compose faylining qolgan qismiga tegilmaydi.
3. **[SSH] Eski o'rnatmalar kalitlarini bekor qilish** (har eski o'rnatma uchun): avval
   `admin revoke-keys --installation <A> --dry-run` (sonlar: kompyuter, agent, telefon kalitlari) → sonlar `admin list` dagi AYNAN
   shu o'rnatma qatori (Id + nom) bilan solishtiriladi — chiqish o'rnatma nomini aytmaydi, noto'g'ri Id yopishtirilsa boshqa
   (masalan, yangi) o'rnatma yopiladi → foydalanuvchi tasdig'i → `admin revoke-keys --installation <A>` → bir necha soniyadan keyin
   yana `--dry-run`: HAMMASI 0 (kompyuter, agent, telefon, sessiya, ochiq kod — ochiq kod `admin list` da ko'rinmaydi; 0 bo'lmasa
   o'sha paytda kimdir kod yaratgan/ulangan — haqiqiy buyruq qayta) → `admin list`: shu o'rnatmada kompyuter 0, agent 0, telefon 0.
   Eski o'rnatmalar o'chirilmaydi (arxiv).
4. **[SSH, so'ng ekran] Yangi o'rnatma** (asosiy kompyuterda, yangi `Oylik.exe`): ma'lumot papkasi (0-bo'lim 7-band) nusxalanadi
   (zaxira), undagi `server.json` bo'lsa — `server.json.eski-<sana>` ga o'zgartiriladi (o'chirilmaydi). Eski `Oylik.exe` va uning
   yorliqlari yangisi bilan almashtiriladi (eski exe qolsa — yangi bo'sh lokal baza ochadi, chalg'itadi). `Oylik.exe` o'rnatish ekranini ochadi →
   **«Yangi o'rnatma (ro'yxatdan o'tish)»** → server manzili, o'rnatma nomi, ro'yxat kaliti (foydalanuvchi teradi) → admin paroli
   BIR MARTA ekranda ko'rinadi — foydalanuvchi o'zi saqlaydi. Kirish → Sozlamalar → **«Agent uchun kod»** (faqat Admin; 10 daqiqa).
5. **[SSH, so'ng ekran] Yangi agent — agent kompyuterida (0-bo'lim 5-band), Windows xizmati** (login'siz ishlaydi, LocalSystem).
   Tray (sozlamalar oynasi) sozlamani O'ZI faylga yozadi (`agent.json`, `agent.secrets`, `agent.db`), xizmatga faqat «uyg'on»
   yuboradi — shuning uchun konsoldagi foydalanuvchiga agent papkasida o'zgartirish huquqi kerak. Sirlar DPAPI LocalMachine bilan
   shifrlangan — shu kompyuterdagi istalgan jarayon ochadi, ularni faqat papka ruxsati himoya qiladi (meros ruxsat O'CHIRILADI).
   Admin SSH, PowerShell (`--install-service` dan OLDIN — o'rnatish darhol papkada fayl yaratadi):
   ```
   $exeDir = "C:\Program Files\Oylik Agent"      # exe — oddiy foydalanuvchi almashtira olmaydigan joyda (xizmat LocalSystem)
   $exe    = "$exeDir\Oylik.Agent.exe"
   $agentHome = "<agent papkasi>"                 # 0-bo'lim 7-band; desktop papkasi EMAS
   $user   = (Get-CimInstance Win32_ComputerSystem).UserName   # konsoldagi foydalanuvchi; bo'sh bo'lsa — foydalanuvchidan so'rang
   New-Item -ItemType Directory -Force $exeDir, $agentHome | Out-Null
   Copy-Item <paket>\Oylik.Agent.exe $exe
   icacls $exeDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX"
   icacls $agentHome   /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "${user}:(OI)(CI)M"
   icacls $agentHome                                   # faqat 3 qator: SYSTEM, Administrators, konsol foydalanuvchisi
   $p = Start-Process $exe -ArgumentList "--install-service --home `"$agentHome`"" -Wait -PassThru; $p.ExitCode   # 0 kutiladi
   sc.exe qc OylikAgent                           # BINARY_PATH_NAME: --service --home "<agent papkasi>"
   $s = (New-Object -ComObject WScript.Shell).CreateShortcut("$env:ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp\Oylik Agent.lnk")
   $s.TargetPath = $exe; $s.Arguments = "--tray --home `"$agentHome`""; $s.WorkingDirectory = $exeDir; $s.Save()
   query user                                     # faqat konsol sessiyasi; boshqalari (ochiq qolgan RDP) — logoff <id>
   # Windows Home'da `query` yo'q — o'rniga: Get-Process explorer -IncludeUserName | Select-Object UserName, SessionId
   ```
   `--home` MAJBURIY (berilmasa papka o'rnatayotgan foydalanuvchi profilidan yoki desktopning `OYLIK_HOME` idan olinadi).
   Qayta o'rnatish kerak bo'lsa — avval `--uninstall-service`. SSH sessiyasi xizmat bilan gaplasha olmaydi (pipe faqat interaktiv
   foydalanuvchiga) — sozlash faqat ekranda. Tray qulfi butun kompyuter uchun bitta: boshqa sessiyada ochiq tray bo'lsa, konsolda
   ikonka chiqmaydi — shuning uchun `query user`. Agentni faqat papka ruxsati berilgan hisob (`$user`) boshqaradi; noutbukda
   boshqa Windows hisobi ham ishlatilsa, Admin unga ham ruxsat beradi: `icacls $agentHome /grant "<hisob>:(OI)(CI)M"` (aks holda
   o'sha hisobning trayi agent papkasini o'qiy olmaydi; xizmat ishlayveradi).
   [ekran] Konsoldagi foydalanuvchi qayta kiradi (yoki yorliqni ochadi) → tray ikonka; serverga ulanmagan agentda «Sozlamalar → Server»
   o'zi ochiladi. Tekshiruv [SSH]:
   `Get-Process Oylik.Agent -IncludeUserName` — 2 jarayon: SYSTEM (xizmat) va konsol foydalanuvchisi (tray). Eski agent papkasi
   ISHLATILMAYDI (yangi, bo'sh agent bazasi). `agent.secrets` boshqa kompyuterda ochilmaydi — zaxiradan boshqa PC'da tiklansa server
   kaliti va terminal paroli qayta kiritiladi.
   - Sozlamalar → **Server**: manzil + agent ulanish kodi → ulandi (yangi agentda terminal yo'q — eski o'rnatma tekshiruvi
     ishlamaydi, to'siqsiz ulanadi).
   - Sozlamalar → **Terminal**: avval **«Dastlabki import: oxirgi necha kun»** (N) — foydalanuvchi qarori: o'tishgacha bo'lgan
     joriy oy tanishlari kerak bo'lmasa N = 0 (faqat hozirdan) yoki 1 (kechagi kun 00:00 dan); kerak bo'lsa — joriy oyning
     1-sanasigacha kunlar: oyna boshi = bugungi sana − N kun, mahalliy 00:00 (misol: 10.12 da N = 9 → 1-dekabr 00:00 dan; 11.12 da
     N = 10; chegara 30). XAVF: avtomatik rejimda (tugmasiz) tarixiy tanishlarning turini server
     tanlaydi — xodimning oynadagi birinchi tanishi Keldi deb olinadi; xodim o'sha yarim tunda ichkarida bo'lgan bo'lsa (tungi
     smena, kech ketish) uning juftlari birinchi uzun tanaffusgacha teskari. N = 0 da ham shu: tarix olinmaydi (xodimlar baribir
     terminaldan olinadi, kursor terminaldagi oxirgi voqeaga), lekin O'RNATISH PAYTIDA ichkarida bo'lgan xodimning keyingi tanishi
     (ketishi) Keldi bo'ladi — N = 1 da kunduzgilar uchun bu yo'q (kechagi kun holatni beradi). Tugma rejimida ikkalasida ham xavf
     yo'q. Mijozda yakshanba va tunda ham tanish bor — oynani
     «bo'sh» paytga qo'yib bo'lmaydi; nazorat — 2-bo'lim qabulidagi xodimma-xodim ko'rik va Davomatda qo'lda tuzatish. Oldingi oy
     dumi o'sha oyga tushadi (joriy oy hisobiga ta'sir qilmaydi). So'ng terminal qo'shiladi: manzil,
     login, parol (foydalanuvchi teradi). Saqlashda agent terminalga ulanib seriyasini oladi — terminal javob bermasa saqlanmaydi
     («Terminal javob bermadi»): 0-bo'lim 5-banddagi TCP tekshiruvi shu kompyuterdan.
   - Agent «Bu o'rnatmada xodim yo'q … «Davom et» bosilguncha boshlanmaydi» deb kutadi — shu paytgacha terminalga xodim va yuz
     yozilmaydi va o'chirilmaydi; faqat terminal rejimi (tugma/avtomatik) agent sozlamasidagidek yoziladi — rejim ESKI agentdagi
     bilan bir xil tanlanadi (0-bo'limda yozib olingan). 4–6-qadamlar orasida desktopda xodim QO'SHILMAYDI (tasdiq sharti «0 xodim»:
     bitta xodim qo'shilsa terminaldan qabul so'ramasdan boshlanadi). «Davom et» oynada ko'rinmasa — tray'ni yopib (ikonka →
     Chiqish; xizmat ishlayveradi) yorliqdan qayta ochish. **Terminal holatidagi foydalanuvchilar va yuzlar soni** (desktop → Sozlamalar → Terminallar)
     0-bo'lim 3-banddagi sonlar bilan solishtiriladi; mos bo'lmasa — to'xtash.
   - O'tish davomida agentning terminal amallari («Xodimlarni qayta yozish», «Terminalni tozalash») BOSILMAYDI.
6. **[ekran] «Davom et»** — bir martalik «terminaldan qabul qilish»: har ismli terminal foydalanuvchisidan xodim (tabel = terminal raqami,
   ism = terminaldagi ism; ismsiz yoki raqami noto'g'ri — o'tkazib yuboriladi), so'ng dastlabki tanishlar. Yuzlar terminalda joyida
   qoladi (agent ularni o'chirmaydi va ustiga yozmaydi). Desktop → Xodimlar: son = terminalning ismli foydalanuvchilari soni.
   Excel yoki qo'lda xodim kiritilmaydi (Excel importi tabelni o'zi beradi — terminal raqamlari bilan mos kelmaydi).
7. **Qabul** (2-bo'lim) — o'chirishdan OLDIN.
8. **[ekran] Ortiqcha yozuvlarni o'chirish** (0-bo'lim 3-banddagi raqamlar, foydalanuvchining shu paytdagi tasdig'i bilan): desktop →
   Xodimlar → o'chirish. Agent ularni terminaldan (yuzi bo'lsa — yuzi bilan) o'chiradi; boshqa foydalanuvchilarga tegmaydi.
   Terminalda qo'lda o'chirilmaydi (dastur orqali — auditda).
9. **[ekran] Okladlar** — buxgalter: birinchi marta xodim kartasida qo'lda yoki Excel importi bilan. Qo'lda — FAQAT kartada (Xodimlar),
   oy qatorida emas: terminaldan kelgan xodim kartasi 0/0, qatorda bitta maydon tahriri ikkinchisini kartadagi 0 ga qaytaradi (0.3.6);
   karta o'zgarishi joriy va keyingi ochiq oylarga tushadi (R9). Excel ishlatilmasa qolgan qismi o'tkaziladi. Importda ko'rib chiqish oynasidagi
   **«yangi yaratiladi: N»** 0 bo'lishi kerak (0 emas — ism yozilishi terminaldagidan farq qilmoqda: to'xtash, import qilinmaydi).
   Joriy oy ochiladi. Birinchi import — FAQAT JORIY oy fayli, «oy sifatida» (R9: karta ham yoziladi). O'tgan oy fayli birinchi
   bo'lsa karta 0/0 qoladi va keyin joriy qatorda bitta maydon tahriri ikkinchisini kartadagi 0 ga almashtiradi (0.3.6 da tuzatiladi);
   «Faqat xodimlar» rejimi ham ishlatilmaydi. Dastur EKSPORT qilgan faylni qayta import qilinmaydi (avans ustuni jami avans —
   «Excel'dan» avansi shishadi, «JAMI» qatori xodim bo'ladi; 0.3.6) — import faqat mijozning o'z manba fayli.
10. **[SSH, so'ng ekran] Boshqa desktoplar:** 4-qadamdagi kabi zaxira, `server.json` nomini o'zgartirish, eski exe va
    yorliqlarni almashtirish → «Mavjud o'rnatmaga ulanish» → ulanish kodi.
11. **[ekran, telefon] Telefonlar** (APK v14, ustidan yangilash): Sozlamalar → Telefonlar → «QR ko'rsatish» → telefonda qayta bog'lash. Bitta telefon
    — bitta qator (qayta bog'lash o'sha qatorni yangilaydi). Sinov: «Keldi» → desktop Davomatda ko'rinadi.
12. **[SSH] Yakun:** `pg_dump` (o'tishdan keyingi), natijalar `oy` ga (sonlar, ismsiz).

## 2. Qabul ro'yxati

- `/api/health` — `version: 0.3.5`; eski o'rnatmalarda faol kalit 0 (`admin list`); eski agent kaliti oxirgi ko'rinishi o'zgarmaydi.
- Xodimlar soni = terminalning ismli foydalanuvchilari; tabellar terminal raqamlari bilan bir xil (desktopda 3–5 ta tanlab).
- Terminal holatida yuzlar soni o'tishdan oldingiga teng (8-qadamdan keyin — o'chirilganlarning yuzlari ayirmasi).
- Davomat: bir nechta xodimda joriy oyning 1-sanasidan beri tanishlar bor — eski serverda yo'q bo'lgan kunlarda ham (ular faqat
  terminaldan qayta o'qiladi); undan oldingi oy tanishlari joriy oy hisobiga kirmaydi.
- Yangi tanish (terminal oldida) 1 daqiqa ichida Davomatda; telefon «Keldi» — ham.
- N > 1 bo'lsa: HAR xodim bo'yicha (Davomat, oy ko'rinishi) birinchi voqea — Keldi, Keldi vaqti xodimning odatdagi kelish
  vaqtiga mos (tungi xodim — kechqurun), juftlar odatdagi smena uzunligida. Teskari juftlar (ketish Keldi, keyingi kelish Ketdi)
  birinchi uzun tanaffusgacha (dam olish kunigacha) davom etadi — dam olishsiz tungi xodimda butun oyna; 12 soatlik tungi smena
  (20→08) teskarisi 12 soatlik «kunduzgi» (08→20) bo'lib odatiy ko'rinadi, uzunlik bilan emas, Keldi vaqti bilan tekshiriladi
  (mashqda shunday chiqdi). Tuzatish — Davomatda qo'lda (buxgalter, foydalanuvchi tasdig'i bilan); ko'p xodimda bo'lsa — to'xtash,
  `oylik` ga.
- Terminal holatida xato yo'q (LastError bo'sh).

## 3. Qaytarish

- **Har qaytarishdan oldin yangi bazadan ham `pg_dump`.**
- 8-qadamgacha terminalda hech narsa o'chmagan va ustiga yozilmagan — qaytarish faqat server va agent: yangi agent xizmati
  to'xtatiladi va o'chiriladi (`Oylik.Agent.exe --uninstall-service`), server — 2-qadamdagi dump'dan va eski tasvir tegi
  (`OYLIK_VERSION`); eski agent — 1-qadamdagi zaxiradan (papka to'liq, exe asl nomiga), `server.json.eski-<sana>` qaytariladi.
- 8-qadamdan keyin: o'chirilgan terminal foydalanuvchilari va yuzlari qaytmaydi — faqat foydalanuvchi qarori bilan.
- Yangi o'rnatmada yozuvlar (oklad, qo'lda voqealar) bo'lgandan keyin qaytarish = ular yo'qoladi — faqat foydalanuvchi qarori bilan.
