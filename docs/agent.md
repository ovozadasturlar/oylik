# Oylik.Agent — terminal ko'prigi (Bosqich 5: zanjir)

Zanjir: **Desktop ↔ Server ↔ Agent ↔ Terminal**. Agent terminal turgan tarmoqdagi kompyuterda turadi (tray), faqat
server (HTTP + SignalR) va Hikvision terminal (ISAPI) bilan gaplashadi. Desktop terminalga to'g'ridan-to'g'ri ulanmaydi,
agent esa desktop bazasiga tegmaydi: o'z bazasi — `%LOCALAPPDATA%\Oylikgent.db` (yoki `OYLIK_HOMEgent.db`, `--home`).
Bu kesh: yo'qolsa serverdan tiklanadi (faqat sozlamalar qayta kiritiladi). Pul ma'lumoti yo'q.

Sikl (har 10 s; server turtkisi — SignalR — kelganda darhol):

- **Xodimlar** server → agent (`GET /api/employees?updatedSince`, turtki yoki har 5 daqiqada) → terminalga `UpsertUser`
  (ID = tabel raqami, ism). **Nofaol xodim hamma terminaldan YUZI BILAN o'chiriladi** (qayta faol qilinsa — serverdagi yuz bilan
  qayta yoziladi). Faqat o'zgargan xodim (tabel, ism, faollik) qayta yoziladi.
- **Davomat** terminal → agent → server (0.3.x): agent yuz voqealarini **xom tanish** sifatida yuboradi
  (`POST /api/v2/terminal/taps`: seriya, SerialNo, vaqt, tabel, tugma holati); Keldi/Ketdi qarorini **server** terminal rejimiga
  qarab chiqaradi (TZ 6.3: Tugma bilan / Avtomatik / Faqat kirish / Faqat chiqish). Server tomonda idempotentlik
  `(o'rnatma, seriya, SerialNo, vaqt)`; voqea Id `hik-tap:{o'rnatma}:{seriya}:{SerialNo}:{vaqt}` (MD5). Eski (v1) agent yozgan voqea —
  xodim, terminal qurilmasi va aniq vaqt bir xil bo'lsa — takror deb tan olinadi (o'tish davri); bu faqat eski voqeaning qurilmasi
  saqlangan bo'lsa ishlaydi (import-legacy uni tiklaydi). A10 (2 daqiqa, bir xil tur) manbalar orasida ham. Har pollda oxirgi 2 kun
  qayta ko'riladi (kursor bo'yicha filtr). Serverda xodimi yo'q tabel (Unknown) 30 kun outbox'da kutadi.
  Server yo'q bo'lsa tanishlar agent.db da turadi, server qaytganda ketadi. **Agent 2 kundan ortiq to'xtab qolsa** — o'sha
  oraliqdagi tanishlar oddiy pollda ko'rilmaydi: o'sha kuni qayta ishga tushiring.
- **Buyruqlar** desktop → server → agent (`GET /api/terminal/commands?pending=true`, turtki yoki har 5 s): yuz olish
  (terminal kamerasi → JPEG serverga va terminalga), rasm yuklash, xodimni o'chirish, hammasini qayta yozish (serverdagi
  yuzlar bilan), rejim (ekranda Kelish/Ketish), tozalash. Natija → `POST …/{id}/result`. Terminal ulanmagan bo'lsa buyruq
  darhol xato bilan qaytariladi (desktop 60 s kutmaydi).
- **Holat** agent → server (`PUT /api/terminal/status`, har 60 s yoki o'zgarishda): ulangan/xato, seriya, IP, model, oxirgi
  so'rov, terminaldagi xodim soni, yuzli tabellar. Desktop «Terminal» sahifasida ko'rsatadi.
- **Import** terminal → server: terminalda bor, serverda yo'q tabel → yangi xodim (ism terminaldan) serverga (`PUT /api/employees`,
  agent kaliti faqat yangi tabel yaratadi). Shunda yuz terminalning o'zida olinadi, desktop o'rnatish shart emas.
- IP o'zgarsa terminal seriya raqami bo'yicha tarmoqdan qayta topiladi (20 s → 2 daqiqagacha pauza bilan).
- **Bitta kompyuterda bitta agent** (0.3.4; `--home`/`OYLIK_HOME` papkasidan mustaqil — `Global\Oylik.Agent.Engine` va
  `Global\Oylik.Agent.Tray` qulflari): argumentsiz qayta ishga tushirish ishlab turgan agentning «Sozlamalar…» oynasini ochadi
  (javob bo'lmasa — «Oylik agent bu kompyuterda allaqachon ishlayapti» xabari); `--service`/`--no-tray`/`--tray` takrori jim chiqadi.
- Log: `<papka>\logsgent-YYYYMMDD.log`.

## Agent ishlayotganini qanday ko'rish mumkin

| Rejim | Tray ikonasi | Qayerda ko'rinadi |
|---|---|---|
| B — Startup (foydalanuvchi kirganda) | **bor** | soat yonida (tray) Oylik ikonasi + desktop «Terminal» sahifasi (server orqali) + log |
| A — Windows service | yo'q (service UI'siz sessiyada ishlaydi) | desktop «Terminal» sahifasi (server orqali) + log |

**Agent ishlayotgani ko'rinib turishi kerak bo'lsa — B (Startup) variantini tanlang.**

Tray ikonasi (B rejimi):

- Ikonaning burchagidagi nuqta holatni ko'rsatadi:
  - yashil — terminal ulangan va server sinxron (yoki server sozlanmagan);
  - sariq — terminal o'chiq yoki server xatosi;
  - qizil — terminal yoqilgan, lekin topilmadi;
  - kulrang — ishga tushmoqda.
- Sichqonchani ikona ustiga olib borilsa, qisqa holat chiqadi: `Terminal: ulangan · oxirgi 10:41`, `Bugun: 12 ta voqea`, `Server: sinxron · oxirgi 10:40`.
- Ikona bosilsa, kichik holat oynasi ochiladi, oxirgi xato matni ham shu yerda ko'rinadi.
- O'ng tugma bosilsa, menyu chiqadi:
  - holat qatorlari;
  - «Holat» — holat oynasini ochadi;
  - «Sozlamalar…» — agentning o'z sozlamalari (server va terminal; pastda «Faqat agent» bo'limi);
  - «Loglarni ochish» — log papkasini ochadi;
  - «Chiqish» — agentni to'xtatadi (terminal davomati to'xtaydi, desktop «Terminal» sahifasida eskirgan holat ko'rinadi).
- Matnlar — agent sozlamasidagi tilda (sukut: o'zbek lotin).

### Tray ikonasi ko'rinmasa

Windows 11 **yangi exe yo'lidagi** tray ikonasini avtomatik yashirin ro'yxatga («^» tugmasi ostiga) qo'yadi. Agent nashr
yo'li o'zgarsa (masalan `bin\Release` → `publish\release\agent`, yoki yangi papkaga o'rnatish) ikona yashirin bo'ladi — bu
agent xatosi emas, agent ishlayapti (log va desktop «Terminal» sahifasi buni ko'rsatadi). Ko'rsatish:

- Sozlamalar → Shaxsiylashtirish → Vazifalar paneli → «Boshqa tizim tray ikonalari» → **Oylik.Agent** → yoqish; yoki
  «^» ni ochib Oylik ikonasini tray'ga sudrab o'tkazish.
- Texnik yo'l (skript/uzoqdan): `HKCU\Control Panel\NotifyIconSettings\<id>` kalitlari ichidan `ExecutablePath` agent exe
  yo'liga teng bo'lganini topib `IsPromoted` = 1 (DWORD) qo'yiladi, so'ng agent qayta ishga tushiriladi:

  ```powershell
  $exe = 'D:\...\Oylik.Agent.exe'   # agentning haqiqiy yo'li
  Get-ChildItem 'HKCU:\Control Panel\NotifyIconSettings' |
    Where-Object { (Get-ItemProperty $_.PSPath).ExecutablePath -eq $exe } |
    ForEach-Object { Set-ItemProperty $_.PSPath -Name IsPromoted -Value 1 -Type DWord }
  ```

Mijozga o'rnatishda (va agent yo'li o'zgarganda) shu qadam bajarilsin. Agent kodi (TrayApp) bunga aralashmaydi.

## O'rnatish: agent kompyuteri (desktop shart emas)

Terminal turgan tarmoqdagi kompyuterda **faqat `Oylik.Agent.exe`** turadi: desktop asosiy kompyuterda qoladi (hisob-kitob), agent esa
terminal davomatini va terminalda qo'shilgan xodimlarni serverga yetkazadi. Yuz terminalning o'zida olinadi (terminal menyusi:
foydalanuvchi qo'shish → yuz).

1. **Asosiy kompyuterda** (desktop, serverga ulangan): Sozlamalar → «Ulanish kodi» → **«Agent uchun kod»**. Kod 6 xonali, 10 daqiqa
   amal qiladi, bir martalik. Shu ekrandagi **Kompyuter ID** ham kerak bo'ladi.
2. **Agent kompyuterida** `Oylik.Agent.exe` ni ishga tushiring (B variant — Startup; yuqorida). Agent hali serverga ulanmagan bo'lsa
   «Sozlamalar» oynasi (Server bo'limi) o'zi ochiladi (0.3.4); keyinchalik — soat yonidagi **^** → Oylik agent ikonasi → o'ng tugma →
   **«Sozlamalar…»**. Shu kompyuterdan qayta ulanish (yangi kod bilan) server shu o'rnatmadagi shu kompyuterning eski agent kalitini
   o'zi bekor qiladi (0.3.4) — «Kompyuterlar» ro'yxatida dublikat paydo bo'lmaydi.
3. **Server** bo'limi (faqat «mavjud o'rnatmaga ulanish»; yangi ro'yxatdan o'tish agentda yo'q — ro'yxat kaliti kerak emas):
   server lokal va/yoki global manzili, asosiy kompyuter ID, kod → «Ulanish». Holat qatori: «Ulangan · Kompyuter ID: …».
   Kalit shu Windows foydalanuvchisi uchun shifrlanadi (DPAPI) — agent keyin ham **shu hisobdan** ishlashi kerak.
   Agent kaliti cheklangan: xodimlar (o'qish + faqat yangi tabel), davomat yuborish, buyruqlar, terminal holati.
   Server manzili keyin o'zgarsa (tarmoq manzili yoki domen) — yangi manzilni kiritib **«Manzillarni saqlash»**: yangi manzil
   mavjud kalit bilan tekshiriladi, faqat manzillar yoziladi (kalit, Kompyuter ID, kursorlar o'sha) — yangi ulanish kodi kerak emas.
   Tugma faqat ulangan agentda yoqiq.
   Kod **«Agent uchun kod»** tugmasi bilan yaratiladi (kod turi yaratuvchidan); kompyuter (desktop) kodi bilan urinilsa server
   rad etadi (`JOIN_KIND_MISMATCH`), oynada «Bu kod kompyuter uchun yaratilgan…» chiqadi va kod ishlatilmaydi.
   **Ulanishdan oldingi tekshiruv (B4).** Agentda yoqilgan terminal bo'lsa (va o'sha o'rnatmaga qayta ulanish bo'lmasa) agent yangi
   o'rnatma xodimlarini (tabel + ism) terminal foydalanuvchilari bilan solishtiradi: o'rnatmada **0 xodim**, terminalda esa
   foydalanuvchi bor — ulanish **to'xtatiladi**, hech narsa saqlanmaydi (avval xodimlarni kompyuterda kiriting yoki Kompyuter ID ni
   tekshiring, so'ng yangi kod); tabel yo'q / ism boshqa (bo'shliq-registr farqsiz, qisqa ism butun so'zli bosh bo'lsa mos),
   javob bermagan terminal yoki boshqa o'rnatmaga o'tish — ro'yxat oynada ko'rsatiladi va ulanish faqat **«Ha»** bilan qo'llanadi
   («Yo'q» — sozlama o'zgarmaydi, qayta urinish uchun yangi kod). Natija logda: `Ulanishdan oldingi tekshiruv (o'rnatma …): N faol
   xodim, M terminalda K foydalanuvchi, mos kelmagan …`.
4. **Terminal** bo'limi: terminal manzili (IP), admin paroli, ☑ «Terminaldan davomat o'qilsin», ☑ «Ekranda Kelish/Ketish»
   (xodim tanlasin). «Tekshirish» — qurilma javobini ko'rsatadi; «Saqlash» — terminal rejimini o'rnatadi va saqlaydi.
   Parol maydoni bo'sh qoldirilsa saqlangan parol o'zgarmaydi.
5. Oyna yopilgach (yoki har saqlashda) agent darhol yangi sozlama bilan ishlaydi: terminal so'raladi, server bilan sinxronlanadi.
   Holat tray ikonasida va «Holat» oynasida.

Terminaldan xodim importi: har 60 s (holat hisoboti bilan) terminaldagi foydalanuvchilar o'qiladi (employeeNo = tabel raqami).
Serverda yo'q tabel → yangi xodim (ism terminaldan) serverga; bor tabel → tegilmaydi; raqam bo'lmagan employeeNo — o'tkaziladi.
Natija logda: `Terminaldan xodim importi: yangi N, bor M, o'tkazildi K`.

Desktop bilan bir kompyuterda bo'lsa ham bazalar alohida (`oylik.db` — desktop, `agent.db` — agent); agent sozlamasi faqat
tray «Sozlamalar…» oynasida.

Agent oddiy foydalanuvchi sessiyasida ishga tushsa, tray o'zi yoqiladi. Xizmat sifatida (`--service`) tray ochilmaydi — tray alohida jarayon (`--tray`). `--no-tray` parametri tray'ni foydalanuvchi sessiyasida ham o'chiradi.

## Yig'ish

```
dotnet publish src/Oylik.Agent -c Release -r win-x64 -o publish/agent
```

Natija: bitta `Oylik.Agent.exe` (self-contained). Uni masalan `C:\Oylik\` ga qo'ying (desktop `Oylik.exe` yonida).

Parametrlar:

- `--home <papka>` — agent papkasi (agent.json, agent.secrets, agent.db, logs). Berilmasa: `OYLIK_HOME`, bo'lmasa `%LOCALAPPDATA%\Oylik`.
- `--no-tray` — foydalanuvchi sessiyasida ham tray ikonasisiz ishlaydi (faqat worker).
- `--service` — Windows xizmati rejimi (UI yo'q, pipe serveri); `--tray` — faqat tray (holat xizmatdan); `--install-service` /
  `--uninstall-service` — xizmatni o'rnatish/o'chirish (Admin). Argumentsiz: xizmat ishlayotgan bo'lsa faqat tray (xizmat papkasi bilan), aks holda worker + tray; agent allaqachon ishlayotgan
  bo'lsa — o'sha agentning «Sozlamalar…»i ochiladi va yangi jarayon chiqadi. Oddiy (tray) agent ishlab turganda `--install-service`
  rad etiladi — avval tray → «Chiqish».
- `--snapshot <papka>` — «Sozlamalar» oynasini 3 tilda (Server/Terminal varaqlari) PNG ga chizadi va chiqadi (UI tekshiruvi; `--home` scratch papka bilan).

## «Sozlamalar» oynasi (Bosqich 8 §6)

Tray → «Sozlamalar…» — desktop uslubida (Semi + AppStyles), chapda bo'limlar: **Server** (manzillar, ulanish holati, Kompyuter ID va
kod, xodimsiz o'rnatma «Davom et»), **Terminallar** (kartalar: nom, rejim, faol/kutilmoqda/o'chiq, manzil/seriya; qo'shish/tahrirlash,
Tekshirish; «Dastlabki import: N kun»), **Terminal amallari** (Yuz olish — xodim tanlab; Xodimlarni qayta yozish; Terminalni tozalash —
tasdiq bilan; buyruq `agent.db` navbatiga yoziladi, agent sikli bajaradi — xizmat alohida jarayonda bo'lsa ham; natija va olingan yuz
oynada), **Jurnal** (agent.json xatosi, oxirgi buyruqlar, log faylining so'nggi qatorlari), **Til** (tray/oyna tili — uz-Latn/uz-Cyrl/ru,
`agent.db`da). Hamma sozlama `agent.json`/`agent.secrets` ga yoziladi. `--snapshot <papka>` har bo'limni 3 tilda PNG qiladi
(`agent-settings-{server|terminals|actions|journal|language}-{til}.png`).

## Sozlama fayli — `agent.json` (Bosqich 8, TZ 6.3)

Agentning **yagona sozlama manbai** — `OYLIK_HOMEgent.json` (yoki `%LOCALAPPDATA%\Oylikgent.json`). Odam ham, AI ham
tahrirlay oladi; tray «Sozlamalar…» oynasi ham shu faylga yozadi. Yonida: `agent.schema.json` (JSON Schema — VS Code sxemani
ko'rsatadi; `docs/agent.schema.json` bilan bir xil, agent o'zi yozib qo'yadi) va `agent.secrets` (sirlar). `agent.db` endi faqat
**holat va kesh**: Kompyuter ID, agent/server ID, har terminal kursori (`TerminalCursors`, seriya bo'yicha), outbox, xodim keshi, bayroqlar.

```json
{
  "$schema": "./agent.schema.json",
  "server": { "local": "http://192.168.1.10:5000", "global": "https://oylik.example.uz" },
  "terminals": [
    { "serial": "DS-K1T343MX20230001", "name": "Asosiy eshik", "url": "192.168.1.2", "mode": "button", "enabled": true, "password": "<saqlangan>" },
    { "serial": "", "name": "Garaj", "url": "192.168.1.3", "mode": "in", "enabled": true }
  ]
}
```

- **Sirlar faylda turmaydi.** Terminal paroli va server kaliti `agent.secrets` da (DPAPI **LocalMachine** — xizmat ham, tray ham
  o'qiydi; fayl boshqa kompyuterda ochilmaydi). Faylga ochiq `"password": "..."` yozilsa agent 1 s ichida o'qib shifrlab saqlaydi va
  o'rniga `"<saqlangan>"` qo'yadi (log: `agent.json: N terminal paroli shifrlab saqlandi`).
- **Maydonlar.** `serial` — terminal kaliti (IP almashsa ham); bo'sh qoldirilsa agent birinchi ulanishda o'zi yozadi (parol/kursor
  manzil kalitidan seriyaga ko'chadi). `name` — eshik nomi (≤ 40, takrorlanmas; bo'sh → «Terminal N»); serverda qurilma nomi shundan
  (desktop davomatda «Kirish», «Garaj» deb ko'radi). `url` — `192.168.1.2` yoki `http://…`. `enabled` — o'chiq terminal so'ralmaydi.
  Eng ko'pi 10 terminal. Izohlar (`//`) va oxirgi vergul ruxsat.
- **Rejimlar (`mode`) — Keldi/Ketdi qarori serverda, agent rejimni yuboradi:**

  | `mode` | Oynada | Terminal ekrani | Qaror |
  |---|---|---|---|
  | `button` (standart) | Tugma bilan | Kelish/Ketish tugmalari | xodim bosgan tugma (`checkIn`/`checkOut`); bosmasa — avtomatik |
  | `auto` | Avtomatik | tugmasiz | xodimning oxirgi holatiga qarab (barcha manbalar: boshqa terminal, telefon, qo'lda): Ketdi/yo'q → Keldi, aks holda Ketdi; ochiq Keldi smena chegarasidan eski bo'lsa — yangi Keldi (A4 «Tasdiqlash kerak») |
  | `in` | Faqat kirish | tugmasiz | har tanish = Keldi |
  | `out` | Faqat chiqish | tugmasiz | har tanish = Ketdi |

  Bir xodimning 2 daqiqa ichidagi bir xil turdagi takrori (A10) manbalar orasida ham yozilmaydi (`Skipped`).
- **Terminal soati (`autoClockFix`, standart `false`).** Agent har ulanishda terminal soatini o'qiydi; farq ±2 daqiqadan oshsa log va holatda
  (`clockDriftSec`). `"autoClockFix": true` — agent o'zi terminalga o'z (server bilan sinxron) vaqtini yozadi, kuniga bir marta (log
  «Terminal soati tuzatildi»). Qo'lda: Sozlamalar → Terminal amallari → «Soatni tuzatish» (natija oynada va jurnalda).
- **Dastlabki import (`initialLookBackDays`, 0–30, standart 30).** Kursori yo'q terminal (yangi terminal yoki `agent.db` yangidan
  yaratilgan) tarixidan necha kun orqaga o'qiladi — 0.3.5: N kun oldingi sananing mahalliy 00:00 idan (o'sha soatdan emas: oyna smena
  o'rtasidan boshlanib avtomatik rejimda juftlar teskari bo'lmasin); `0` — faqat hozirdan. `agent.json` da bo'lgani uchun baza yo'qolsa ham saqlanadi;
  o'zgarsa keyingi tick'dan. Oynada — Terminallar → «Dastlabki import: N kun». Eski agentning `agent.db` dagi qiymati birinchi
  ishga tushishda bir marta shu maydonga ko'chadi (0–30 ga qisilib).
- **Xato faylda** (noma'lum rejim/maydon, takror seriya/nom/manzil, nom uzun, JSON sintaksisi) — fayl butunlay rad etiladi, agent
  **oxirgi to'g'ri sozlama** bilan ishlaydi; log va trayda qator bilan: `agent.json 12-qator: rejim noma'lum "kirish" (button | auto | in | out)`.
- **Qayta ishga tushirmasdan.** Fayl kuzatiladi (1 s debounce) — saqlangach sikl darhol yangi sozlama bilan tick qiladi. Agent o'zi
  yozganda (seriya aniqlandi, terminal yangi IP'da topildi, desktopdan rejim buyrug'i) atomar yozadi (tmp → rename).
- **Barcha yoqilgan terminallar parallel** (Bosqich 8 §2–3, API v2 §6). Har tick: xodimlar pull → buyruqlar → har terminal (o'z
  ulanishi, paroli, kursori, yozuv/yuz belgilari `TerminalEmployees`): seriya aniqlash, IP qidiruv, **soat farqi** (`/ISAPI/System/time`,
  ±2 daqiqadan oshsa log va holatda `clockDriftSec`), agent.json rejimi terminal ekraniga (`button` → Kelish/Ketish tugmalari,
  `auto`/`in`/`out` → tugmasiz), xodimlar/yuzlar (yangi terminalga hammasi; nofaol xodim hammasidan o'chadi), terminal foydalanuvchilari
  importi va yuz importi (birinchi topilgan terminaldan serverga), voqealar → **xom tanishlar** (`Taps` outbox: seriya, SerialNo, vaqt,
  tabel, tugma holati). So'ng serverga: `PUT /api/v2/terminals` (ro'yxat o'zgarganda; faqat seriyasi ma'lumlar) → `POST
  /api/v2/terminals/status` (har terminal, DeviceId = `hik-terminal:{seriya}` — agentdan) → `POST /api/v2/terminal/taps`.
  **Keldi/Ketdi qarorini agent chiqarmaydi** — server rejim bo'yicha (A4/A10 manbalar orasida ham). Javob: Accepted/Duplicate/Skipped —
  yetkazildi; **Unknown** (tabel serverda yo'q) — outbox'da qoladi, xodim importidan keyin qayta yuboriladi (30 kundan keyin tashlanadi).
  v1 `PUT /api/terminal/status` o'tish davrida birinchi terminal uchun qoladi (eski desktop paneli, AgentId).
- **O'qish oynasi (0.3.5).** Kursorli terminal har tick'da oxirgi muvaffaqiyatli o'qishdan beri (+1 soat zaxira, kamida 2 kun,
  ko'pi bilan **35 kun**) tarixini o'qiydi — agent uzoq to'xtasa yoki terminal tarmoqdan uzilsa ham oradagi tanishlar yo'qolmaydi
  (takrorlari serverda Duplicate). Oxirgi o'qish vaqti `TerminalCursors.PolledAt` da (sxema versiyasi o'zgarmagan). Uzilish 35 kundan
  uzun bo'lsa terminal holatida 7 kun «N kun uzilish — <sana> dan oldingi tanishlar o'qilmadi».
- **Terminal sbros** (tarixi tozalanib SerialNo qaytadan boshlansa): agent oxirgi SerialNo kursordan kichik ekanini ko'rib `Epoch++`,
  kursor 0 (log «Terminal tarixi tozalangan»); tanish kalitida vaqt bor — eski bilan to'qnashmaydi.
- **Eski outbox.** v5 ga o'tishda jo'natilmagan voqealar tanishga aylanadi (tugma holati agent qaroridan); serverda o'tish davri takrori
  (o'sha xodim/qurilma/vaqt) — Duplicate.
- **Eski agent.db (v3) dan o'tish.** Birinchi ishga tushishda `agent.json` yo'q bo'lsa agent.db dagi sozlama (manzillar, kalit, bitta
  terminal, kursor) faylga ko'chiriladi: rejim `TerminalRequireConfirm` → `button`, aks holda `auto`; nom «Terminal 1»; kursor
  seriya bo'yicha; eski ustunlar tozalanadi (endi o'qilmaydi). Kalit/parol boshqa Windows hisobida shifrlangan bo'lsa ko'chmaydi —
  logda aytiladi, qaytadan kiritiladi. Log: `Sozlama agent.db dan agent.json ga ko'chirildi (1 terminal)`.

## Ikki manzil, server kimligi, manzilni o'zi topish (TZ 6.1)

Agent ham desktop kabi `ServerConnection` bilan ishlaydi (lokal — asosiy, global — zaxira; bitta kalit):

- **Yo'naltirish.** So'rov lokalga; ulanish umuman o'rnatilmasa (rad etildi, DNS, 3 s ulanish timeout'i) — global tekshirilib shu
  so'rov bir marta globalga, keyingilar globalda qoladi; lokal har 30 s **fonda** tekshiriladi, tirilsa qaytiladi. Serverga yetib
  borib uzilgan so'rov (masalan voqea POST) zaxirada takrorlanmaydi — outbox keyingi tick'da qayta uradi (voqea Id deterministik —
  takror zararsiz). Yo'l almashganda SignalR hub tirik manzil bilan qayta quriladi.
- **Server kimligi.** Birinchi muvaffaqiyatli ulanishda serverning `ServerId` si `agent.db` ga eslab qolinadi (JOIN'da ham, siklda
  ham). Shundan keyin boshqa ID (yoki ID'siz) qaytargan manzilga kalit/kod/voqea yuborilmaydi — holatda «Manzil boshqa serverga
  tegishli», keyingi tick'da qayta. Sozlamalar → Server: ikkala manzil anonim health bilan tekshiriladi; ikki xil ID → saqlanmaydi
  («Lokal va global manzil boshqa-boshqa serverga tegishli»); eslab qolingandan boshqa server → tasdiq «Shu serverga o'tilsinmi?
  Ulanish kaliti bekor bo'ladi…» (standart tugma **«Yo'q»**, Enter rad etadi): «Ha» → yangi `ServerId`, kalit o'chadi, holat
  «Ulanmagan», hub to'xtaydi — asosiy kompyuterdan yangi ulanish kodi bilan qaytadan ulanish kerak (Kompyuter ID qoladi). ID
  qaytarmaydigan eski server faqat hali hech narsa eslab qolinmagan bo'lsa qabul qilinadi.
- **Manzilni o'zi topish.** Sozlamada faqat global yozilib «Ulanish»/«Manzillarni saqlash» bosilsa — LAN'dan `ServerId` bo'yicha
  qidiriladi (shlyuzi bor adapterlarning xususiy /24 diapazoni, `lanPort`/5000), topilsa `http://ip:port` lokalga avtomatik yoziladi
  (xabarda ko'rinadi), topilmasa faqat domen qoladi. Ish o'rtasida lokal IP javob bermasa ham qidirilib lokal yangilanadi (5
  daqiqada ko'pi bilan bir marta; domen/kompyuter nomi lokal almashtirilmaydi). Log: `Server lokal manzili topildi: …`.

## Tiklash (agent bazasi yo'qolganda / yangi agent)

`agent.db` — kesh; yo'qolsa yoki agent boshqa kompyuterga ko'chsa, sozlamalar (JOIN + terminal) qayta kiritiladi, qolgani o'zi tiklanadi:

- **Davomat tarixi.** Kursor 0 (yangi baza) bo'lgan birinchi pollda agent terminaldan oxirgi **N kun** voqealarini o'qiydi
  (Sozlamalar → Terminal → «Dastlabki import: oxirgi necha kun», 0–30, standart 30; `agent.json` `initialLookBackDays`),
  xom tanishlar sifatida tartib bilan serverga yuboradi (qarorni server chiqaradi). **N = 0** — tarix olinmaydi: kursor
  terminalning joriy oxirgi SerialNo'siga qo'yiladi, davomat faqat hozirdan (log: `Dastlabki import o'tkazib yuborildi: kursor N`).
  Serverda shu tanish (o'rnatma, seriya, SerialNo, vaqt) allaqachon bo'lsa yoki eski agent voqeasi bilan mos kelsa (yuqorida) —
  «takror» deb qaytadi, qayta yozilmaydi; agent ularni yetkazilgan deb belgilaydi. **Diqqat (0.3.5):** eski agent voqealari
  yangi formulada boshqa Id'ga ega — qurilmasi tiklanmagan eski voqeaga mos tanish (masalan, merge'da A o'rnatmada qoldirilgan
  oy) qayta o'qilsa YANGI voqea bo'lib yoziladi. Shuning uchun ishlab turgan agentning kursori yo'qotilmaydi: yangi agent eski
  `agent.db` bilan, o'sha papkada ishga tushiriladi (`docs/otkazish-b.md`), «Dastlabki import» faqat haqiqiy yangi o'rnatishda. Tartib: avval terminaldagi serverda yo'q tabellar xodim sifatida
  serverga (import), so'ng voqealar — shunda noma'lum tabel voqealari ham tushadi. Server bo'lmasa (oflayn) dastlabki import
  keyingi pollga qoldiriladi (kursor 0 qoladi). Log: `Terminaldan dastlabki import: N voqea (30 kun)`.
- **Xodimsiz o'rnatma (Bosqich 8 §0.2).** Serverdan xodimlar **0** bo'lsa (Kompyuter ID xato bo'lishi mumkin — 05.12 hodisasi)
  Sozlamalar → Server varag'ida va logda «Bu o'rnatmada xodim yo'q — Kompyuter ID to'g'rimi?»; terminaldan xodim/yuz/voqea
  importi foydalanuvchi **«Davom et»** bosmaguncha boshlanmaydi (`State.ImportConfirmed`; holat hisoboti va buyruqlar
  ishlaydi). Xodimi bor o'rnatma — avvalgidek, tasdiqsiz.
- **Boshqa Kompyuter ID ga qayta ulanish (§0.1, B4 G1).** Avval ulanishdan oldingi tekshiruv va tasdiq (yuqorida, «O'rnatish» 3-band;
  oynada ogohlantirish «Boshqa o'rnatmaga o'tish: oldingi tanishlar qayta yuborilmaydi»). Tasdiqlangach: xodim keshi (terminalga
  yozuv va yuz belgilari bilan) tozalanadi va yangi o'rnatmadan qayta olinadi; terminal kursorlari **saqlanadi** (`Epoch` +1) —
  oldingi voqealar qayta o'qilmaydi va eski o'rnatmaga yetkazilganlari qayta yuborilmaydi; outbox'dagi **jo'natilmagan** (va
  «noma'lum tabel») tanishlar **yangi o'rnatmaga** yuboriladi (xom tanish — tabel bo'yicha, qaror serverda); «Davom et» tasdig'i
  qaytadan so'raladi. O'sha Kompyuter ID ga qayta ulanish — tekshiruvsiz, hech narsa tozalanmaydi. Log: `Boshqa o'rnatmaga o'tildi:
  xodim keshi tozalandi (N xodim…); M terminal kursori saqlandi (epoch +1) …; K jo'natilmagan tanish yangi o'rnatmaga yuboriladi`.
- **Server texnik rejimda (503).** Holat yoki tanishlar yo'li 503 qaytarsa — tanishlar outbox'da qoladi, server qaytgach yuboriladi;
  takror yozilmaydi. Javobda `Retry-After` bo'lsa (server texnik rejimi — 60 s) agent serverga keyingi urinishni shu vaqtgacha
  suradi, **ko'pi bilan 5 daqiqa** (uzunrog'i 5 daqiqaga qisiladi): pauzada serverga birorta so'rov ketmaydi, terminal o'qish va
  outbox'ga yozish davom etadi, holat qatorida «Server texnik rejimda — keyingi urinish HH:mm:ss da». Sarlavha yo'q — keyingi
  tick'da qayta. Log (pauza boshida bir marta): `Server texnik rejimda (503): serverga keyingi urinish N s dan keyin …`.
- **Xodimlar.** Serverdan to'liq tortiladi; terminaldagi serverda yo'q tabellar serverga yaratiladi (yuqoridagi import).
- **Yuzlar.** Har holat oralig'ida (60 s) terminal foydalanuvchilari ro'yxati bilan: terminalda yuzi bor, agent hali yuzini
  yozmagan/tekshirmagan xodim — serverda yuz yo'q bo'lsa terminaldan yuklab serverga qo'yiladi (server mavjud yuz ustiga
  yozmaydi); serverda bor bo'lsa terminaldagisi qoladi, faqat belgilanadi (qayta yuklanmaydi). Har xodim bir marta; terminal
  xatosi — keyingi oraliqda qayta. Yangi agentning birinchi yozuvida ham terminaldagi mavjud yuz ustiga serverdagisi
  yozilmaydi. Log: `Terminaldan serverga N yuz ko'chirildi`.
- **Terminaldagi boshqa odam (0.3.5, G6-lite).** Terminalda xodim tabeli raqamida BOSHQA odam bo'lsa — yuzi bor, ismi xodim ismiga
  mos emas (`NameMatch`: kirill↔lotin, apostrof, so'z tartibi farqsiz) va yozuvni agent yaratmagan — agent uni yozmaydi, o'chirmaydi
  va yuzini xodimga ko'chirmaydi; terminal holatida «tabel N: terminaldagi ism boshqa — tegilmadi». Belgida terminal qaytargan ism
  saqlanadi (`TerminalName`). «Xodimlarni qayta yozish» (PushAll) — ongli tasdiq bilan ustidan yozadi.

## Windows foydalanuvchisi va papka

Agentning hamma narsasi bitta papkada: `agent.json` (sozlama), `agent.secrets` (parollar/kalit, DPAPI **LocalMachine** — istalgan
hisob, shu jumladan `LocalSystem` xizmati o'qiydi), `agent.db` (holat/kesh), `logs\`. Standart — o'rnatgan foydalanuvchining
`%LOCALAPPDATA%\Oylik`; xizmat o'sha papkaga `--home` bilan ko'rsatiladi (`--install-service` buni o'zi qiladi). Eski v3 bazadagi
CurrentUser kalit/parol birinchi ishga tushishda o'sha foydalanuvchi nomidan ko'chiriladi — shuning uchun **yangilashdan keyin
birinchi marta agentni o'sha foydalanuvchi ishga tushirsin** (keyin xizmat LocalSystem'da ham ishlaydi).

## A variant — Windows xizmati + tray (tavsiya: kompyuter yonishi bilan, kirishdan oldin ham) (Bosqich 8 §4)

PowerShell'ni **administrator** sifatida oching (agent o'rnatilgan foydalanuvchi nomidan — uning `%LOCALAPPDATA%\Oylik` papkasi ishlatiladi):

```powershell
& "C:\Oylik\Oylik.Agent.exe" --install-service            # yoki: --install-service --home "D:\OylikData"
```

Nima bo'ladi: `OylikAgent` («Oylik Agent») xizmati yaratiladi — `Oylik.Agent.exe --service --home <papka>`, avtomatik start,
`LocalSystem`, yiqilsa 5 s/30 s/60 s dan keyin qayta ishga tushadi; darhol start qilinadi. Xizmatda UI yo'q — holat logda va
desktopda; **tray** uchun Startup'ga alohida yorliq: `Oylik.Agent.exe --tray` (argumentsiz eski yorliq ham ishlaydi — xizmat
ishlayotganini ko'rib **o'zi faqat tray** bo'ladi, logda «Xizmat ishlayapti — bu jarayon faqat tray»).

Tray ↔ xizmat: lokal named pipe (`Oylik.Agent.<xesh>`, faqat shu kompyuter — Administrators/SYSTEM/interaktiv foydalanuvchi):
tray har 3 s holat suratini oladi, Sozlamalar saqlangach xizmatga «wake» yuboradi. Sozlamaning o'zi kanal orqali yurmaydi —
tray `agent.json`/`agent.secrets`/`agent.db` ga yozadi, xizmat faylni kuzatadi va har tick holatni qayta o'qiydi. Xizmat javob
bermasa tray birinchi qatorda «Xizmat javob bermayapti…» deydi; tray menyusidagi «Trayni yopish» xizmatni to'xtatmaydi.

O'chirish: `Oylik.Agent.exe --uninstall-service` (Admin) — xizmat to'xtatilib o'chiriladi; fayllar qoladi.
Qo'lda (sc bilan) o'rnatish ham mumkin — `binPath` da `--service --home "<papka>"` bo'lsin.

**Xizmat bilan o'rnatish tartibi (mijozda):**
1. Agent kompyuteri — doim yoqiq, terminal tarmog'ini ko'radigan (noutbuk emas); `Oylik.Agent.exe` ni `C:\Oylik\` ga nusxalang.
2. Shu foydalanuvchi nomidan bir marta argumentsiz ishga tushiring → tray → «Sozlamalar…»: Server (asosiy kompyuterdan ulanish kodi), Terminallar
   (har eshik: nom, manzil, parol, rejim) → agent.json/agent.secrets `%LOCALAPPDATA%\Oylik` da; eski (v3) agent bo'lsa sozlama o'zi ko'chadi.
3. Tray → «Chiqish», keyin Admin PowerShell: `& "C:\Oylik\Oylik.Agent.exe" --install-service` → `sc query OylikAgent` → RUNNING.
4. Startup'ga yorliq: `"C:\Oylik\Oylik.Agent.exe" --tray` (eski argumentsiz yorliq ham o'zi faqat tray bo'ladi).
5. Tekshiruv: trayda «Terminallar: N/N ulangan», desktop Davomatda tanish eshik nomi bilan; log — `%LOCALAPPDATA%\Oylik\logs`.

## B variant — faqat Startup (xizmatsiz: foydalanuvchi kirganda worker + tray bitta jarayonda; eski usul)

Administrator huquqi shart emas. Agent foydalanuvchi Windows'ga kirgandan keyin ishga tushadi. Oyna ochilmaydi, faqat tray'da ikona turadi.

```powershell
schtasks /Create /TN "Oylik Agent" /TR '"C:\Oylik\Oylik.Agent.exe"' /SC ONLOGON /RL LIMITED /F
schtasks /Run /TN "Oylik Agent"          # hozir ishga tushirish
schtasks /Delete /TN "Oylik Agent" /F    # o'chirish
```

Yoki: `Win+R` → `shell:startup` → `Oylik.Agent.exe` ga yorliq qo'ying.

Farqi: service kompyuter yonishi bilan ishlaydi, lekin ko'rinmaydi. Startup varianti faqat foydalanuvchi kirgandan keyin ishlaydi va tray'da ko'rinib turadi.

Ikkalasini birga o'rnatmang: bitta kompyuterda bitta agent dvigateli ishlaydi (0.3.4) — oddiy agent ishlab turganda
`--install-service` rad etiladi; xizmat o'rnatilgan bo'lsa Startup'dagi yorliq `--tray` bilan (faqat holat oynasi) bo'lsin.

## Tekshirish

1. `logs\agent-*.log` faylida `Oylik.Agent ishga tushdi: ... rejim: tray` (Startup) yoki `rejim: headless` (service) yozuvi bor. Startup rejimida tray'da Oylik ikonasi ham ko'rinadi.
2. Tray → «Sozlamalar…»: Server «Ulangan · Kompyuter ID: …», Terminal «Tekshirish» → qurilma javobi.
3. Desktop (serverga ulangan) → «Terminal» sahifasi: agent holati (ulangan, seriya, IP, xodim/yuz soni, oxirgi so'rov ≤ 60 s).
4. Terminalda yuz tanitib ko'ring. 10–20 soniyada serverga yetadi, desktop Davomat ekranida ko'rinadi.

Agentni qo'lda sinash uchun: `Oylik.Agent.exe --home <scratch papka>`. To'xtatish: tray menyusida «Chiqish» (`--no-tray` bilan ishga tushgan bo'lsa — Task Manager).
