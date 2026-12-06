# Reja: agentda bir nechta terminal, rejimlar, xizmat (Bosqich 8)

Mijoz talabi (2026-12-05): «Bitta agentga istalgancha terminal qo'shiladi va shu agentda boshqariladi (har terminalga alohida
agent — xato). Terminallar ro'yxati, har qatorda rejim: (1) Kelish/Ketish tugmasi orqali — standart; (2) so'ramay, oxirgi
amalga qarab o'zi aniqlaydi; (3) faqat kirish; (4) faqat chiqish (eshik tashqarisidagi terminal faqat kirish, ichkaridagisi
faqat chiqish). Kirish 2–3 joydan, chiqish ham. Agent UI qulayroq va zamonaviyroq bo'lsin.»

Bosqich 7 (`reja-server-markaz.md`) bilan birga: **qaror serverda**, agent — yupqa ko'prik.

## 0. Oldin qilinadi — 05.12 hodisasidan mustahkamlash (oy-agent, 2–3 kun, hozirgi arxitekturada)

1. **Qayta ulanishda kesh.** `JoinAsync` boshqa `InstallationId` ga ulansa — xodim keshi va yuz/xodim belgilari tozalanadi,
   terminal kursori **saqlanadi** (eski voqealar qayta import qilinmaydi). Hozir eski o'rnatma xodimlari keshda qolib «takroriy
   tabel» bo'lib voqealar o'tkazib yuboriladi.
2. **Bo'sh o'rnatmaga ogohlantirish.** Serverdan xodimlar `0` bo'lsa — oynada va logda «Bu o'rnatmada xodim yo'q — Kompyuter ID
   to'g'rimi?» → terminaldan import foydalanuvchi «Davom et» bosmaguncha boshlanmaydi.
3. **«Dastlabki import: N kun»** — Sozlamalar → Terminal: `0–90`, standart 30; `0` = faqat hozirdan (kursor terminalning
   joriy oxirgi SerialNo'siga qo'yiladi).
4. **Devices o'rnatma bo'yicha** (oy-exe, server) — terminal qurilma yozuvi `(InstallationId, Id)`; voqea Id'lari o'zgarmaydi.
5. **Yo'riqnoma 0-qadam.** O'rnatish/yangilashdan oldin serverda SQL: `Installations` soni/nomi, har birida xodim/voqea,
   `JoinCount`, `ApiKeys` turlari; bittadan ko'p bo'lsa — qaysi biri haqiqiy, foydalanuvchi tasdiqlaydi.
6. **Tarmoq (vs).** Shu mijozda terminal faqat Wi-Fi tomondan ko'rinadi (simli portlar izolyatsiya qilingan) — agent joylashuvi
   tarmoqqa bog'liq, yo'riqnomada tekshiriladi; terminallarga routerda IP rezervatsiyasi tavsiya.

Testlar: soxta server ikki o'rnatma bilan — qayta ulanish kesh/kursor; 0 xodim → import to'xtaydi; `N=0` → kursor, voqea yo'q.

## 1. Model (Bosqich 7 bilan) — sozlama AGENTDA, server nusxasi faqat ko'rsatish/tiklash uchun

Foydalanuvchi qarori (2026-12-05, `oylik` orqali, oldingi «nomni desktopda tahrirlash» o'rniga): terminal sozlamasi
(nom/eshik, manzil, rejim, yoqiq/o'chiq) **to'liq agentda** — agent belgilaydi va o'zgartiradi. Desktop terminalni
boshqarmaydi; faqat o'qiydi va xodim rasmini yuklaydi.

**Sozlama fayli — `%LOCALAPPDATA%\Oylik\agent.json`** (yoki `OYLIK_HOME\agent.json`): odam ham, sun'iy intellekt ham tahrirlay
oladigan yagona manba — terminallar ro'yxati (`serial`, `name`, `url`, `mode`, `enabled`) va server manzillari (lokal/global).
Agent UI ham shu faylga yozadi. `agent.db` faqat **holat va kesh**: kursorlar (`LastSerialNo`, `Epoch`), outbox, xodim keshi,
yozish belgilari, oxirgi holat.
- (a) **Sirlar faylda ochiq turmaydi:** terminal parollari va server kaliti DPAPI bilan alohida (`agent.secrets`). Faylga ochiq
  parol yozilsa — agent o'qib shifrlaydi va fayldan o'chiradi (`"password": "<saqlangan>"`).
- (b) **Validatsiya:** sxema (JSON Schema `docs/agent.schema.json`), takror seriya/nom, nom ≤ 40, rejim 4 tadan biri, URL
  http/https. Xato bo'lsa agent **oxirgi to'g'ri sozlama** bilan ishlashda davom etadi; log va tray'da aniq xabar
  («agent.json 12-qator: rejim noma'lum "kirish"»).
- (c) **Qayta ishga tushirmasdan qo'llanadi** — `FileSystemWatcher` (+ 1 s debounce, atomar yozish: tmp → rename).

**Serverda nusxa (`Terminals`, o'rnatma bo'yicha, yozuvchi — FAQAT agent):** `Serial` (kalit — IP almashadi), `Name`, `Mode`,
`Enabled`, `OwnerAgentId`, `Model`, `Firmware`, `LastIp`, `LastSeenAt`, `LastError`, `UsersCount`, `FacesCount`, `ClockDriftSec`.
Vazifasi: desktop ko'rsatishi («Ali 08:12 — Garaj eshigidan kirdi»; «Garaj eshigi: 10:00 dan javob bermayapti») va agent
almashsa / `agent.db` yo'qolsa tiklash (yangi agent serverdagi ro'yxatni `agent.json` ga taklif qiladi — parollar qaytadan).
Server va desktop bu ma'lumotni **yozmaydi**. Agent har holat hisobotida to'liq ro'yxatni yuboradi (`TerminalStatusDto.Terminals[]`,
DeviceId/seriyani agent o'zi beradi — server formulani bilmaydi).

**Rejimlar (`mode`):**
| # | Fayl qiymati | Nomi (UI) | Qaror |
|---|---|---|---|
| 1 | `button` | **Tugma bilan** (standart) | terminal ekranida Kelish/Ketish tugmasi; tur — xodim bosgan tugma (`checkIn`/`checkOut`) |
| 2 | `auto` | **Avtomatik** | so'ramaydi; tur — xodimning **oxirgi holatiga** qarab (barcha manbalar: boshqa terminal, telefon, qo'lda) |
| 3 | `in` | **Faqat kirish** | har tanish = Keldi; terminal ekranida tugma yo'q |
| 4 | `out` | **Faqat chiqish** | har tanish = Ketdi; tugma yo'q |

Rejimni agent belgilaydi (faylda), Keldi/Ketdi **qarori serverda** — server agent yuborgan rejimni ishlatadi (zid emas).

**Terminal nomi:** eshik nomi («Asosiy», «Garaj», «Orqa eshik», «Eshik 1») — foydalanuvchi model/seriyani eslab qololmaydi.
≤ 40 belgi, agent ichida takrorlanmas, bo'sh bo'lsa «Terminal 1», «Terminal 2». Terminal `Devices` qatorining nomi serverda
`Terminals.Name` dan olinadi (ikki joyda turmaydi). Mavjud bitta terminal sozlamasi (agent.db) → birinchi ishga tushishda
`agent.json` ga ko'chiriladi (rejim: RequireConfirm → `button`, aks holda `auto`). Chegara 10 terminal.

## 2. Oqim: xom tanish → server qarori (TZ 4.2 qoidalari o'zgarmaydi)

1. Agent terminaldan voqeani oladi va **xom tanish** sifatida yuboradi: `POST /api/terminal/taps`
   `{terminalSerial, serialNo, occurredAt, employeeNo(tabel), buttonStatus?, faceOk}`. Agent Kelish/Ketish qarorini **chiqarmaydi**.
2. Server: tabel → xodim (o'rnatma ichida), terminal `Mode` → tur: (1) tugma; (2) oxirgi voqea **barcha manbalar bo'yicha**
   (A1 saralash, bekor qilinganlar hisobga olinmaydi): oxirgisi Out yoki yo'q → In, aks holda Out; (3) In; (4) Out.
3. Takror (A10): bir xodim, bir xil tur, 2 daqiqa ichida — **manbalar orasida ham** (chap terminalda Keldi, 1 daqiqadan keyin
   o'ngda yana Keldi → takror, yozilmaydi); tur boshqa bo'lsa — yoziladi.
4. Ketma-ket ikki Keldi (3-rejimda kechagi Chiqish unutilgan) — **A4**: birinchisi ochiq (`OpenNoOut`) → «Tasdiqlash kerak»,
   ikkinchisi yangi juftlik. Yoziladi, yo'qolmaydi. (TZ 4 o'zgarmaydi.)
5. Idempotentlik — serverda: `TerminalTaps` yagona kalit `(InstallationId, TerminalSerial, SerialNo, OccurredAt)`; voqea Id =
   `hik-tap:{InstallationId}:{Serial}:{SerialNo}:{OccurredAt}` (deterministik). O'tish davri: server eski formula Id'sini ham
   hisoblab, bor bo'lsa takror deydi (eski agent yozgan voqealar ikkilanmaydi).
6. **Terminal sbros** (voqealar tozalansa SerialNo qaytadan boshlanadi): agent SerialNo kamayganini ko'rsa `Epoch++`, kursor 0,
   logda «Terminal tarixi tozalangan»; `OccurredAt` kalitda bo'lgani uchun yangi voqealar eski bilan to'qnashmaydi.
7. **Terminal soati:** har holat oralig'ida agent terminal vaqtini server vaqti bilan solishtiradi; farq > 2 daqiqa → terminalga
   vaqt/zona yoziladi (ISAPI ruxsat bersa), bo'lmasa holatda «Soat farqi: N daq» (A12 ogohlantirish qoladi).
8. Terminal ekrani rejimga qarab: (1) tugmalar; (2)(3)(4) tugmalar yashirin, (3)/(4) da qotirilgan status — haqiqiy qurilmada
   tekshiriladi, qo'llab-quvvatlanmasa server roli yetarli.

## 3. Xodimlar va yuzlar — har terminalga, server orqali

- Yuz **bir marta** olinadi (agent UI orqali istalgan terminalda, yoki desktopdan rasm), serverda saqlanadi, agent **barcha**
  yoqilgan terminallarga yozadi; nofaol xodim hammasidan olinadi; yangi terminal qo'shilsa — unga avtomatik to'liq yozish
  (buyruqsiz), holatda progress.
- **Terminalni boshqarish faqat agentda** (tray UI): `CaptureFace(employee, terminal)` — yuzni terminal kamerasida olish,
  `SetMode` (rejim faylda), `WipeUsers`, `PushAll` — agent UI tugmalari. Desktopdan `TerminalCommands` orqali qoladigan
  yagona buyruq — **`UploadFace(employeeId, jpeg)`**: desktop rasmni serverga qo'yadi, agent hamma terminalga tarqatadi.
  Eski `CaptureFace/SetMode/WipeUsers/PushAll` buyruqlari desktopdan olib tashlanadi (o'tish davrida server ularni «agentda
  bajariladi» xatosi bilan qaytaradi).

## 4. Agent: Windows xizmati + tray UI (vs g)

- Bugun noutbuk qayta yonganda agent o'zi ko'tarilmadi — tray dasturi faqat foydalanuvchi kirgandan keyin ishlaydi.
  **Yechim:** `Oylik.Agent.exe --service` — Windows xizmati (login'siz, tokdan keyin o'zi), `Oylik.Agent.exe --tray` — alohida
  UI jarayoni. UI terminallar ro'yxatini **server API** orqali boshqaradi; parollar — xizmatga lokal kanal (named pipe, faqat
  lokal Admin) orqali, xizmat DPAPI (LocalMachine) bilan saqlaydi. O'rnatish: `--install-service` (Admin), tray Startup'da.
- **Talab (hujjatda):** agent uyga ketadigan/yopiladigan noutbukda emas — doim yoqiq, terminal tarmog'ini ko'radigan
  qurilmada (shu mijozda: simli izolyatsiya tufayli Wi-Fi tomondagi doimiy kompyuter yoki router sozlamasi).
- Holat: har terminal onlayn/oflayn (N daqiqa javob yo'q → belgi), soat farqi, xodim/yuz soni — desktop Face ID panelida va trayda.

## 5. Desktop (`oy-exe`) — faqat o'qiydi

- Sozlamalar → Face ID terminallar: **ro'yxat faqat ko'rish** — katta harfda nom, ostida kulrang «model · seriya · IP»,
  rejim, holat («Ulangan», «10:00 dan javob bermayapti»), xodim/yuz soni, soat farqi. Tahrir tugmalari yo'q; izoh: «Terminal
  sozlamalari agentda (agent.json)».
- Xodim → «Yuz qo'shish» → faqat «Rasm yuklash» (server → agent → hamma terminal). «Terminalda olish» — agent UI'da.
- Davomat ekrani, kun tafsiloti, hisobotlar/vedomost — voqea manbasi eshik nomi bilan («Garaj · 08:12»). Nom berilmagan —
  «Terminal 1», «Terminal 2».

## 6. Agent UI (`oy-agent`) — zamonaviy, a–g dan keyin

- Tray → «Sozlamalar…»: Server (manzillar, ulanish/holat), **Terminallar** (ro'yxat: Nom, Manzil yoki seriya bo'yicha
  topilgan, Parol, Rejim combobox (4 ta), Yoqiq, «Tekshirish», holat; Qo'shish / Tahrirlash / O'chirish — hammasi
  `agent.json` ga yoziladi, parol — DPAPI), **Terminal amallari** (Yuz olish: xodim + terminal; Xodimlarni qayta yozish;
  Tozalash — Admin tasdig'i), Jurnal (oxirgi hodisalar, fayl xatolari). 6.1 seriya bo'yicha qidiruv — topilganlar ro'yxati,
  tanlab qo'shish. Dizayn: Avalonia (desktop bilan bir xil uslub) — hozirgi oynaning o'rniga.
- `agent.json` ni tashqaridan tahrirlash (odam/AI) — UI 1 s ichida yangilanadi; xato faylda — oynada qizil banner (qator + sabab).

## 6a. Arxitektura mustahkamlash (manba darajasida, `oylik` tekshiruvi)

Ish vaqtida qoida bajarilgan (desktop agentni ham, terminalni ham bilmaydi), lekin manbada zaif joylar bor:
- `Oylik.Agent.csproj` Desktop'dagi `Strings.cs` va `Localization.cs` ni link qiladi; `Strings.cs` da agent matnlari va
  `Data.Agent.AgentStatus` turi — agent matnlari **Agent loyihasiga** ko'chadi (`src/Oylik.Agent/Resources/AgentStrings.cs`,
  uz-Latn / uz-Cyrl / ru), Desktop `Strings.cs` da agent matni qolmaydi.
- **Arxitektura testi** (`tests/Oylik.Core.Tests/ArchitectureTests.cs`): Desktop `Oylik.Data.Agent` va `Oylik.Data.Terminal`
  ni ishlatmaydi; Agent `OylikDbContext` va `PayrollService` ni ishlatmaydi; Server agent Id formulasini bilmaydi.
- Contracts DTO o'zgarishlari (taps, terminals, name/mode, status DeviceId) — faqat `oy`.

## 7. Bosqichlar, taqsimot, muddat

1. §0 mustahkamlash — oy-agent, 2–3 kun (hozirgi arxitekturada, tezda mijozga).
2. `oy`: Contracts (taps, terminals, commands), TZ §6.3 «Ko'p terminal, rejimlar, agent xizmati» — 2 kun (B0 ichida).
3. `oy-exe` (server): Terminals/TerminalTaps, nom/rejim endpointi, qaror mantig'i (Core), idempotentlik, egalik, holat; desktop
   paneli (nom kartasi, manba nomi) — 1–2 hafta (B1 ichida).
4. `oy-agent`: xizmat + tray, xom tanish oqimi, epoch/soat, har terminalga yozish, yangi UI, testlar (soxta terminal ×3: 4 rejim,
   takror, sbros, soat) — 3–4 hafta (B1–B2 bilan parallel).
5. Mijozda: ikkinchi terminal — agentda qo'shish (nom, rejim) → avtomatik yozish → tekshiruv (Kirish terminalida tanish →
   Davomatda Keldi, Chiqishda → Ketdi, manba nomlari to'g'ri, A4 holati «Tasdiqlash kerak»da).

### Bajarilganlar (2026-12-06, oy-agent; commitlar)

| Bo'lim | Holat | Commit |
|---|---|---|
| §0 mustahkamlash (rejoin kesh/outbox, bo'sh o'rnatma «Davom et», «Dastlabki import: N kun», EventId eski formula) | ✅ | e9c236b |
| §1 agent.json + agent.secrets kutubxonasi (sxema, qator raqamli validatsiya, atomar yozish, kuzatuv) | ✅ | 6b29cc5 |
| §1 agent.db v4: sozlama faylda, kursorlar seriya bo'yicha, v3 migratsiyasi; bridge/model agent.json'dan | ✅ | f3fdbdb |
| §6 Terminallar ro'yxati (eski oynada) | ✅ | 30c0205 |
| §4 Windows xizmati (`--service`, `--install-service`) + alohida tray (`--tray`), named pipe | ✅ | dfab1c1 |
| §6a agent matnlari Agent loyihasida (AgentStrings, 3 til), ArchitectureTests istisnosiz | ✅ | 7ed1c29 |
| §6 yangi Sozlamalar oynasi (desktop uslubi, 5 bo'lim); agent.db v5 (terminal bo'yicha belgilar, tanishlar outbox'i, epoch) | ✅ | 7377fa5 |
| §2–3 agent: barcha yoqilgan terminallar parallel, xom tanishlar → server qarori, PUT terminals/status v2, sbros epoch, soat farqi, Unknown qayta | ✅ | 97e166f |
| §2 server: Terminals/TerminalTaps, 4 rejim qarori, A10 manbalar orasida, idempotentlik, egalik, v2 buyruqlar (oy-exe) | ✅ | ec12884, f023459 |
| Uchdan-uchgacha: 1 agent + 3 terminal (Kirish/Chiqish/Avtomatik) + 2 desktop + telefon | ✅ | `tests/Oylik.Server.Tests/EndToEnd/MultiTerminalTopologyTests.cs` |

**Ochiq qolganlar:**
- Terminal vaqtini tuzatish (ISAPI `PUT /ISAPI/System/time`) — hozir faqat o'lchash/ogohlantirish (`clockDriftSec`).
- Haqiqiy qurilmada ISAPI rejim tekshiruvi (`in`/`out`/`auto` da tugmalar yashirinadimi, qotirilgan status) — mijozda.
- v1 `PUT /api/terminal/status` (AgentId, eski desktop paneli) — `LegacyDesktopSync` o'chirilganda olib tashlanadi.
- §0.4 Devices o'rnatma bo'yicha `(InstallationId, Id)` — oy-exe (B2.0 dan keyin); shundan keyin `AgentSettingsTests.Rejoin_…` qat'iylashadi
  (hozir o'sha terminal A→B o'tganda v2 status 400 «DeviceId boshqa qurilmaga tegishli»).
- Mijozda ikkinchi terminal (§7.5) — o'rnatishda.

## 8. Ochiq savollar (foydalanuvchiga)

1. 4 rejim nomlari: «Tugma bilan», «Avtomatik», «Faqat kirish», «Faqat chiqish» — ma'qulmi?
2. Yuz olish («Terminalda olish») — har safar terminal tanlanadimi yoki bitta «yuz olish terminali» belgilanadimi?
3. «Faqat kirish»da ketma-ket ikki Keldi — A4 bo'yicha yoziladi, birinchisi «Tasdiqlash kerak»ga tushadi. Shu qoladimi?
4. Agent joyi: doim yoqiq qurilma (xizmat) — mijozda qaysi kompyuter? (Noutbuk — yomon joy.)
