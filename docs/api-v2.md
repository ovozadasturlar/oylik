# API v2 — server-markaziy Oylik (Bosqich 7, B yo'li) — Contracts dizayni

Maqsad: desktop yupqa klient (`docs/reja-server-markaz.md`), hamma ma'lumot serverda, qoidalar (TZ §4) serverda.
Bu hujjat `src/Oylik.Contracts` uchun manba; DTO o'zgarishi faqat `oy` orqali. Telefon (APK) v1 endpointlarida qoladi.

## 1. Umumiy qoidalar

- Yo'llar `/api/v2/...`. `GET /api/health` → `{status, version, serverId, lanPort, protocol: 2}`; klient `protocol` mos
  kelmasa ishlamaydi («Dastur yangilansin» / «Server yangilansin»). v1 desktop sinxron yo'llari (`PUT /api/employees`,
  `GET /api/attendance/events?sinceSeq`) o'tkazishdan keyin desktop kaliti uchun `426 Upgrade Required` (telefon uchun qoladi).
- Autentifikatsiya: `X-Api-Key` (o'rnatma kaliti — kompyuter) **+** `Authorization: Bearer <sessiya>` (foydalanuvchi).
  Sessiya `POST /api/v2/auth/login` dan; rol har so'rovda serverda tekshiriladi. Agent — `X-Api-Key` (Kind=Agent), sessiyasiz.
- Hamma vaqt — ISO 8601 UTC (`timestamptz`), sana — `yyyy-MM-dd`, pul — `long` (so'm), kun — `decimal`.
- Har o'zgaruvchan yozuvda `rowVersion` (string). `PATCH/PUT` eski `rowVersion` bilan → `409 ROW_CONFLICT` + joriy yozuv.
- Xatolar — ProblemDetails: `{status, title, code, detail?, current?}`. Kodlar: `NO_PERMISSION`, `PERIOD_CLOSED`,
  `PERIOD_OPEN_EXISTS`, `ROW_CONFLICT`, `VALIDATION`, `NOT_FOUND`, `PROTOCOL_MISMATCH`, `SESSION_EXPIRED`,
  `EMPLOYEE_HAS_HISTORY`, `LINE_NOT_EMPTY`, `TERMINAL_OWNED`, `INSTALLATION_NOT_EMPTY`, `INVALID_CREDENTIALS` (401 login).
- Realtime: SignalR `/hub/sync` (mavjud), yangi mavzular: `Payroll(periodId)`, `Employees`, `Events`, `Schedules`,
  `Settings`, `Users`, `Terminals`, `Audit`. Har yozuvdan keyin server `Nudge`, klient faqat kerakli sahifani qayta so'raydi.
- Sahifalash faqat katta ro'yxatlarda (`audit`, `events`): `?after=<cursor>&limit=500`.

## 2. Kirish, hisoblar, rollar

| Metod | Yo'l | Kim | Vazifa |
|---|---|---|---|
| POST | `/api/v2/auth/login` `{login, password}` → `{token, expiresAt, user:{id, login, name, role}}` | kalit | sessiya (12 soat, uzaytiriladi) |
| POST | `/api/v2/auth/logout` | sessiya | sessiyani yopish |
| GET | `/api/v2/users` · POST · PATCH `/{id}` `{name?, role?, isActive?, rowVersion}` | Admin | hisoblar |
| POST | `/api/v2/users/{id}/password` `{newPassword}` | Admin / o'zi | parol |
| GET | `/api/v2/sessions` · DELETE `/{id}` | Admin | faol sessiyalar, bekor qilish |

Rollar (mavjud): **Admin** (hammasi, oy yopish/qayta ochish, hisoblar, terminal buyruqlari), **Buxgalter** (oylik, xodimlar,
davomat tuzatish), **Rahbar** (faqat ko'rish), **Qorovul** (faqat Davomat → Bugun, voqea qo'shish yo'q). Birinchi o'rnatmada
server `admin` hisobini ro'yxatdan o'tish kaliti bilan yaratadi (`POST /api/installations` javobida bir martalik parol).

## 3. Oylik (TZ §3.2–3.4, §4.1, §5.2–5.5)

| Metod | Yo'l | Rol | Vazifa |
|---|---|---|---|
| GET | `/api/v2/periods` → `[{id, year, month, status, closedAt, rowVersion}]` | Admin, Buxgalter, Rahbar (Qorovul — 403, maoshsiz) | oylar |
| POST | `/api/v2/periods` `{year, month}` | Buxgalter | yangi oy (ochiq oy bo'lsa `PERIOD_OPEN_EXISTS`; qatorlar faol xodimlardan) |
| POST | `/api/v2/periods/{id}/close` `{force}` · `/reopen` | Admin | R8 qarz zanjiri serverda; tasdiqlanmagan voqea bo'lsa va `force` yo'q → 200 + `warnings` (oy ochiq qoladi); reopen → qayta ochilgan oylar ro'yxati |
| GET | `/api/v2/periods/{id}` → `PayrollPageDto` | Admin, Buxgalter, Rahbar | jadval: qatorlar (xodim, oklad, stavka, kun, jami, avans, qoldiq, qarz, davomat maslahati A9, jadvalli soat, nofaol/tarixli belgilari, rowVersion), xulosa, tarmoq filtri uchun `branchId` |
| PATCH | `/api/v2/periods/{id}/lines/{employeeId}` `{daysWorked?, monthlySalary?, dailyRate?, note?, branchId?, rowVersion}` → qator + xulosa | Buxgalter | katak yozish (R2–R4, R7, R11); yopiq oy → `PERIOD_CLOSED` |
| DELETE | `/api/v2/periods/{id}/lines/{employeeId}` | Buxgalter | oy jadvalidan olib tashlash (kun 0, avans yo'q — `LINE_NOT_EMPTY`) |
| POST | `/api/v2/periods/{id}/copy-attendance` `{employeeIds?}` | Buxgalter | A9 ko'chirish (kunbay) |
| GET | `/api/v2/periods/{id}/advances?employeeId=` · POST `{employeeId, date, amount, note}` · DELETE `/api/v2/advances/{id}` | Buxgalter | avanslar (5.3) |
| GET | `/api/v2/periods/{id}/sheet` → `PaySheetDto` | Admin, Buxgalter, Rahbar | vedomost/hisob varaqasi ma'lumoti (5.11) — PDF desktopda yasaladi |
| GET | `/api/v2/periods/{id}/export` → `ExportDto` | Admin, Buxgalter, Rahbar | Excel eksport ma'lumoti (5.8) — fayl desktopda |
| POST | `/api/v2/import` `{year, month, rows[], employeesOnly}` → `ImportResponse` | Buxgalter | Excel import (5.7) — fayl desktopda o'qiladi (Client/Excel), tuzilma serverga; `employeesOnly` — faqat xodimlar. 0.3.5: xodim ism bo'yicha `NameMatch` kaliti bilan bog'lanadi (kirill↔lotin, apostrof turlari, so'z tartibi; q/k, x/h, o'/u — boshqa ism); bitta kalitga ikki xodim — bog'lanmaydi va yaratilmaydi (ogohlantirish); oklad/kunlik — TZ R9 (o'tgan oy fayli kartaga tegmaydi) |

## 4. Xodimlar, tarmoqlar, jadvallar, sozlamalar

| Metod | Yo'l | Rol | Vazifa |
|---|---|---|---|
| GET | `/api/v2/employees?includeInactive=` · POST · PATCH `/{id}` · DELETE `/{id}` | Buxgalter | 3.1, 5.4 (tarixli xodim o'chmaydi — `EMPLOYEE_HAS_HISTORY`, nofaol qilinadi); avtomatik tabel — 1..999 999 dagi eng kattasi + 1, kompyuterdan mustaqil (0.3.4; Excel importi ham shu qoida; oraliq tugasa — Xodimlar 409, import 400); PATCH Oklad/qo'lda Kunlik — karta + barcha ochiq oy qatorlari (R9) |
| GET | `/api/v2/employees/{id}/face` · PUT (jpeg) · DELETE | Buxgalter | yuz (server → agent → terminallar) |
| GET/POST/PATCH/DELETE | `/api/v2/branches` | Buxgalter | 3.9; DELETE — faqat xodimi yo'q tarmoq (aks holda 409 VALIDATION) |
| GET/POST/PATCH/DELETE | `/api/v2/schedules` | Buxgalter | 5.10, H1–H3 |
| PUT | `/api/v2/employees/{id}/schedule` `{scheduleId?, fromDate, firstWorkDay?}` | Buxgalter | biriktirish (H9) |
| PUT/DELETE | `/api/v2/employees/{id}/days/{date}` `{kind: off\|shift\|excused, paid?, start?, durationMin?, note?}` | Buxgalter | dam / boshqa smena / sababli kun (H8, 8) |
| GET/PUT | `/api/v2/settings` `{companyName, daysInMonth, hoursPerDay, policy:{graceMinutes, overtime:{mode, coefficient?, hourlyRate?}}, quickEntry, rowVersion}` | Admin | 5.6 (ko'rinish lokal) |

## 5. Davomat (TZ §3.7, §4.2, §8)

| Metod | Yo'l | Rol | Vazifa |
|---|---|---|---|
| GET | `/api/v2/attendance?year=&month=&employeeId=` → `AttendanceMonthDto` | hamma | kunlar jadvali (A1–A8 natijasi serverda), kun tafsiloti uchun voqealar, manba nomi (eshik), belgilar |
| GET | `/api/v2/attendance/today` → `TodayDto` | hamma | Bugun paneli (Ichkarida/Ketdi/Kechikmoqda/Kelmagan, H12) |
| GET | `/api/v2/attendance/pending` | Buxgalter | Tasdiqlash kerak (OpenNoOut/OrphanOut); 0.3.5: `windowStart`/`windowEnd`, `suggestedAt` oraliq ichida |
| POST | `/api/v2/attendance/events` `{employeeId, type, occurredAt, note, id, resolvesEventId}` | Buxgalter | qo'lda voqea (A11, audit); `resolvesEventId` — Tasdiqlash ro'yxatidan (0.3.5) |
| POST | `/api/v2/attendance/events/{id}/void` `{reason}` | Buxgalter | bekor qilish (A11) |
| GET | `/api/v2/audit?from=&to=&employeeId=&after=` | Admin, Buxgalter | 5.9 |

Telefon (v1; 0.3.5 — pair'ga ixtiyoriy `hardwareId`, `previousToken`; har so'rovda `X-Oylik-Hardware-Id`): `POST /api/devices/pair`, `GET /api/employees`, `POST /api/attendance/events`, `…/void`,
`GET /api/attendance/events?sinceSeq`. Telefon tokeni v2 ning birorta yo'liga kirolmaydi (test).

## 6. Terminallar va agent (Bosqich 8, `docs/reja-agent-kopterminal.md`)

| Metod | Yo'l | Kim | Vazifa |
|---|---|---|---|
| PUT | `/api/v2/terminals` `[{serial, name, mode, enabled, model?, firmware?, lastIp?}]` | agent | ro'yxat nusxasi (yozuvchi faqat agent); boshqa agent egalik qilgan seriya → `TERMINAL_OWNED` |
| POST | `/api/v2/terminals/status` `[{serial, online, lastSeenAt, lastError?, usersCount, facesCount, clockDriftSec, deviceId}]` | agent | holat (DeviceId'ni agent beradi) |
| GET | `/api/v2/terminals` | desktop | faqat o'qish (nom, rejim, holat) |
| POST | `/api/v2/terminal/taps` `[{terminalSerial, serialNo, occurredAt, employeeNo, buttonStatus?, faceOk}]` → `{accepted, duplicate, unknown}` | agent | xom tanish → server qarori (rejim) → voqea; idempotent `(installation, serial, serialNo, occurredAt)` |
| GET | `/api/v2/terminal/commands?pending` · POST `/{id}/result` | agent | buyruqlar (faqat `UploadFace` desktopdan; `PushAll` agent o'zi) |
| POST | `/api/v2/terminal/commands` `{type: UploadFace, employeeId}` | Buxgalter | rasm yuklash tarqatish |
| GET | `/api/v2/employees?updatedSince=` | agent | xodimlar (tabel + ism + faol) — mavjud |

Qarorlar (B1.5, 2026-12-06): tartib — agent avval `PUT terminals`, keyin `status` (DeviceId), keyin `taps` (holat yo'q → 400 «avval status»).
**Auto** rejimida oxirgi ochiq Keldi smena chegarasidan (xodim `MaxShiftMinutes`, yo'q bo'lsa 16 soat — A2/H14) eski bo'lsa yangi tanish
**Keldi** (eskisi ochiq qoladi → «Tasdiqlash kerak»). O'tish davri takrori: o'sha xodim + o'sha DeviceId + aynan o'sha OccurredAt bilan
v1 voqea bo'lsa → `Duplicate` (eski formula serverda yo'q). `faceOk=false` → yozilmaydi (`Skipped`). Voqea Id =
MD5(`hik-tap:{installation}:{serial}:{serialNo}:{occurredAt UTC}`). Buyruqlar v2 da v1 DTO turlari bilan (`ApiV2.Routes.TerminalCommands`):
desktop faqat `UploadFace`; v1 buyruq yo'llari eski desktop uchun `LegacyDesktopSync` o'chirilguncha qoladi.

## 7. Ko'chirish va boshqaruv

| Metod | Yo'l | Kim | Vazifa |
|---|---|---|---|
| POST | `/api/v2/admin/import-legacy` (JSON: `Oylik.LegacyExport.exe <oylik.db> <chiqish.json>` chiqishi; B2.7 gacha `Oylik.exe --export-legacy`) → `{tables:{name, rows}, sums:[{period, total, advance, remainder}]}` | Admin sessiyasi; «bo'sh» = Periods/Lines/Advances yo'q | bir martalik ko'chirish, tranzaksiya; Id'lar saqlanadi. Staff — Id bo'yicha eski desktop qiymatlari bilan almashtiriladi (snapshot sinxron); Events — Id bo'yicha birlashtiriladi (serverda borlari o'tkaziladi, Warning); seed tarmoq/jadval/sozlama almashtiriladi; desktop Audit → AuditLog («desktop-import»); RolePins ko'chirilmaydi (server hisoblari), PIN/ApiKey/ServerUrl export'ga yozilmaydi; Devices/EmployeeFaces/Terminals tegilmaydi |
| GET | `/api/v2/admin/summary` | Admin | o'rnatma holati: xodim/voqea/oy soni, oxirgi zaxira, agent/terminal holati, sxema versiyasi |
| POST | `/api/v2/admin/bootstrap` `{registrationKey, installationId}` → `{login, password, created}` | kalitsiz, ro'yxat kaliti | B1 dan oldingi o'rnatmada admin yaratish / admin parolini tiklash (sessiyalar yopiladi, audit) |

## 8. Desktopda qoladigan narsalar

`%LOCALAPPDATA%\Oylik\server.json` (manzillar — 6.1, o'rnatma kaliti DPAPI), `ui.json` (til, mavzu, oyna, oxirgi tarmoq
filtri), `logs\`. Sessiya tokeni faqat xotirada. Hech qanday baza/kesh yo'q; «Server yo'q» ekrani; forma xotirada.

## 9. Sinov

- `Oylik.Server.Tests`: har endpoint rol bo'yicha (403), yopiq oy (409 PERIOD_CLOSED), rowVersion (409), R/A/H qoidalari
  serverda (Core testlari o'zgarmaydi), telefon tokeni v2 ga kirolmaydi, protokol mos kelmasa 426.
- Uchdan-uchgacha topologiya: 2 desktop + agent (soxta terminal ×2) + telefon → bitta TestServer; eski `oylik.db` →
  `import-legacy` → sonlar va yig'indilar.

## 10. Mustaqil tekshiruvdan keyin (B4, 2026-12-07) — yuqoridagi jadvallardan ustun

Shartnoma (Contracts) o'zgarishlari — hammasi ixtiyoriy oxirgi parametr (eski klient buzilmaydi):

- **Idempotentlik.** `CreateAdvanceRequest.Id`, `CreateManualEventRequest.Id` — klient Guid'i (dialog ochilganda bir marta;
  qayta urinishda o'sha). Shu Id bor va maydonlar bir xil → o'sha yozuv qaytadi (yangisi yozilmaydi); farqli → `409 ID_CONFLICT`.
  `ImportRequest.RequestId` — Excel import kaliti: bajarilgan bo'lsa avvalgi `ImportResponse` (30 kun saqlanadi); boshqa mazmun →
  `409 ID_CONFLICT`. Kalit oy/qator tekshiruvidan oldin: oy keyin yopilgan bo'lsa ham takror avvalgi natijani oladi.
  **Ma'lum cheklov:** o'chirilgan avans yoki voqea uchun tombstone yo'q — o'chirilgandan KEYIN kelgan eski takror (o'sha Id) uni
  qayta yaratadi. Desktop saqlagach Id'ni yangilaydi, shuning uchun bu faqat javob yo'qolib, keyin o'chirilib, so'ng eski so'rov
  qayta yuborilgan holatda bo'ladi.
- **Chegaralar** (`ApiV2.MaxMoney` = 10 mlrd, `MaxOvertimeCoefficient` = 10, `MaxDaysWorked` = 31) — hamma pul/kun kiritishida,
  **commit'dan oldin** `400 VALIDATION`. Avans sanasi — oy ichida.
- **Excel import** mavjud xodim kartasini o'zgartirmaydi (oklad/stavka faqat oy qatoriga); kartani yangilash — faqat `employeesOnly`.
- **Qator:** `DELETE …/lines/{employeeId}` — pul (Total, avans) yoki davomat bor bo'lsa `409 LINE_NOT_EMPTY` (jadvalli ham);
  `POST …/lines/{employeeId}` — faol xodimni ochiq oyga qo'shish.
- **Kun istisnosi:** `DayOverrideRequest.BreakMinutes` — null = shablon tanaffusi (H13.3), 0 = tanaffussiz.
- **Xodim ortiqcha ish siyosati (H13.7):** `EmployeeV2Dto.Overtime`, `UpdateEmployeeRequest.Overtime` / `ClearOvertime`.
- **Vaqt zonasi:** `LoginResponse.TimeZoneId` (IANA) — desktop hamma sana/vaqtni shu zonada ko'rsatadi va kiritadi.
- **Jadvalli jami eskirmaydi:** voqea qabul qilinganda (telefon, terminal, void) server faqat voqeasi kelgan xodimlarning ochiq oydagi
  jadvalli qatorlarini qayta hisoblaydi va o'sha oyga `Payroll` nudge yuboradi; kunbay xodim — faqat nudge (davomat ustunlari, A9);
  ochiq oyda qatori yo'q — nudge yo'q. Qo'lda kiritish (desktop) — to'liq qayta hisob, avvalgidek. Qabul qilingandan keyingi qayta
  hisob xatosi logga yoziladi, javob 200 (voqea saqlangan). O'qish yo'llari (`GET period`, `/periods`, `sheet`, `export`) eskirgan
  jami qaytarmaydi.
- **Mashina kalitlari:** `GET /api/v2/admin/keys` → `ApiKeyDto[]`, `POST /api/v2/admin/keys/{id}/revoke` (Admin; joriy kalit — 409).
- **Join turi** kodni yaratuvchi belgilaydi: `CreateJoinCodeRequest(kind)`; JOIN'dagi `kind` farq qilsa 400.
- **Qayta ulanish dublikatsiz (0.3.4):** `JoinInstallationRequest.MachineId` — kompyuter identifikatorining xeshi (32 hex; desktop —
  MachineGuid + Windows foydalanuvchi SID, agent — MachineGuid; xom qiymat yuborilmaydi). JOIN shu o'rnatmadagi shu turdagi faol
  kalitlarni bekor qiladi: `MachineId` teng, yoki eski (identifikatorsiz) kalitning nomi teng (katta-kichik harfga qaramay). Boshqa
  o'rnatmalarga tegilmaydi; audit `ApiKey · Replaced`, hub ulanishi uziladi; JOIN'dan keyin `Devices` turtkisi.
- **Bitta telefon — bitta qator (0.3.5; foydalanuvchi qarori 2026-12-09):** `PairDeviceRequest.HardwareId` — telefon
  identifikatorining xeshi (32 hex, ANDROID_ID'dan; xom qiymat yuborilmaydi). Shu o'rnatmada shu `HardwareId`li qator (faol yoki
  uzilgan) bo'lsa yangisi yaratilmaydi — o'sha qator qayta bog'lanadi: yangi token (eskisi 401), yangi nom, `PairedAt` = bog'langan
  vaqt, faol; `Device.Id` o'zgarmaydi (voqealar manbasi uzluksiz); audit `Device · Rebound`. Bunday qator bo'lmasa — `previousToken`
  (telefonda qolgan eski token, egalik isboti) shu o'rnatmadagi qatorga mos kelsa o'sha qator qayta bog'lanadi va identifikatorsiz
  bo'lsa `HardwareId` yoziladi. Telefon har Bearer so'rovida `X-Oylik-Hardware-Id` yuboradi (APK v14+): token qatorida identifikator
  yo'q bo'lsa (v12 dan ustidan yangilangan) — yoziladi, shu o'rnatmada boshqa qatorda shu qiymat bo'lsa — o'zgartirilmaydi. Nom bo'yicha
  hech qachon moslanmaydi; terminal qatorlari qayta bog'lanmaydi; merge'da `HardwareId` saqlanadi. Eski `Device · Replaced` yozuvlari
  (0.3.5 oraliq build'lari) tarixda qoladi. `POST /api/devices/{id}/deactivate` — audit `Device · Deactivated` (faqat faoldan uzilganda).
- **Tasdiqlash ro'yxati oralig'i (0.3.5; foydalanuvchi qarori 2026-12-09):** `PendingEventDto.WindowStart`/`WindowEnd` — qo'shiladigan
  voqea vaqti oralig'i (butun daqiqa, chegaralar kiradi): ochiq Keldi uchun Ketdi — Keldi'dan keyin, xodimning keyingi voqeasidan va
  juftlik chegarasidan (A2 16 s; jadvallida H14) oldin; yetim Ketdi uchun Keldi — oldingi voqeadan va chegaradan keyin, Ketdi'dan oldin.
  Oraliq bo'sh — ikkalasi `null` (faqat bekor qilish). `SuggestedAt` — har doim oraliq ichida (smena oxiri/boshi, bo'lmasa 18:00/08:00),
  sig'masa `null`. `CreateManualEventRequest.ResolvesEventId` bilan server idempotentlik kalitidan keyin tekshiradi: hal bo'lgan —
  `409 ALREADY_RESOLVED`; oraliqdan tashqari yoki tur mos emas — `400 OUTSIDE_WINDOW`. A1–A12 qoidalari o'zgarmagan.
- **Terminal qatorlari (0.3.5):** `DeviceDto.IsTerminal` — agent terminali yoki ko'chirishdagi «Terminal (ko'chirilgan)»; desktop
  «Telefonlar»da ko'rsatmaydi. `POST /api/devices/{id}/deactivate` terminal qatoriga — 409 (agent sozlamalarida boshqariladi).
- **Desktop kaliti yolg'iz yozmaydi:** `LegacyDesktopSync` sukut `false`. Desktop kaliti bilan chaqiriladigan pairing-codes, join-codes,
  devices (ro'yxat/uzish), yuz PUT, terminal buyruqlari — v2 sessiya + rol (Admin yoki Buxgalter) talab qiladi. 0.3.5: kompyuter va
  agent ulanish kodi (join-codes) — faqat Admin (Buxgalter — `403 NO_PERMISSION`); telefon kodi va qurilmalar — Admin yoki Buxgalter.
- **import-legacy:** fayl `Settings.InstallationId` ≠ so'rov o'rnatmasi → `409 INSTALLATION_MISMATCH`
  (`?allowInstallationMismatch=true` — ongli ravishda; desktop sukut «Yo'q» bilan so'raydi; ogohlantirish yoziladi). Yozuvdan keyin,
  **commit'dan oldin** shu tranzaksiyada bazadan qayta o'qib solishtiriladi: javobdagi `Tables`/`Sums` — bazadan, `Expected` — fayldan
  (RolePins va Devices ko'chirilmaydi va sanalmaydi). Son yoki yig'indi farqi, voqea yozilmagan, yetim, boshqa o'rnatmada, farqli
  (xodim/tur/vaqt) yoki manbasi boshqa o'rnatmada/yo'qolgan bo'lsa → rollback + `409 IMPORT_MISMATCH` (Detail: «sabab: son (≤5 Id)»;
  `current` — bazadan o'qilgan javob). Terminal manbasi: hech qayerda yo'q qurilma o'sha Id bilan «Terminal (ko'chirilgan)» bo'lib
  yaratiladi; qurilma faqat boshqa o'rnatmada bo'lsa — 409 (avval `admin merge-installation`). Voqea offset'i o'rnatma zonasidan;
  tombstone serverdagi faol nusxani nofaol qiladi; audit maydonlari kesiladi, EmployeeId/PeriodId to'ldiriladi.
- **Tiklash** faqat server operatoridan (server konsoli/CLI, audit bilan); ro'yxat kaliti faqat YANGI o'rnatma yaratadi.
  `POST /api/installations` — urinishlar cheklangan (429).
- **Parol va kirish (1i):** yangi parol kamida `ApiV2.MinPasswordLength` = 8 belgi (eski qisqa parol bilan kirish ishlaydi).
  Ketma-ket 5 noto'g'ri parol → hisob vaqtincha qulf: 1 daqiqa, qulfdan keyingi har xato ikki barobar (2, 4, 8, ko'pi bilan 15);
  qulf davomida to'g'ri parol ham `429 ACCOUNT_LOCKED` (Detail — qolgan daqiqa, `Retry-After` — soniya); qulfdan tashqari
  muvaffaqiyatli kirish hisoblagichni nolga tushiradi; parol o'rnatish va `admin reset-password` qulfni ochadi; qulf auditga yoziladi.
  Noma'lum login doim 401, qulflanmaydi. Login limiti IP + login (kichik harf) juftligi bo'yicha (`Oylik:LoginPermitsPerMinute`, 10)
  — kodsiz 429; IP bo'yicha qo'pol chegara `Oylik:LoginIpPermitsPerMinute` (60). O'z parolini o'zgartirish — `CurrentPassword`
  majburiy (Admin ham; noto'g'ri → `403 INVALID_CREDENTIALS`). Sessiya: mutlaq chegara 7 kun va ochilgan mashina kalitiga bog'liq —
  boshqa kalit yoki yangilanishdan oldingi sessiya → `401 SESSION_EXPIRED` (desktop qayta kirishni so'raydi).
- **Texnik xizmat rejimi** (`admin maintenance on|off`, bayroq bazada): `/api` ostidagi GET/HEAD/OPTIONS bo'lmagan har so'rov
  → `503 MAINTENANCE` + `Retry-After` (autentifikatsiyadan oldin — telefon/agent 401/4xx olmaydi, navbatida saqlaydi). Istisnolar:
  login/logout, JOIN, import-legacy, `admin/keys` (+revoke), `users`/`sessions`, `join-codes` (o'tkazish yo'riqnomasi §4–§10) va
  v2 `POST attendance/events/{id}/void` (aynan shu shakl; yaqin takrorni bekor qilish, yo'riqnoma §1.7 (4); rol o'zgarmaydi —
  Admin/Buxgalter). Qo'lda voqea qo'shish, v1 telefon voqeasi va v1 bekor qilish — 503.
- **O'rnatmalarni birlashtirish** (`admin merge-installation`): A dagi telefonlar B ga ko'chadi (token o'sha); telefon hali A xodim
  Id'larini yuboradi — B da taxallus (alias) jadvali: v1 `POST events` A Id'ni B xodimiga almashtiradi, v1 `GET employees` taxallus
  Id'larni `IsActive=false` bilan beradi; B xodimlari qayta yuboriladi (telefon ro'yxati yangilanadi).
