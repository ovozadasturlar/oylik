# Reja: qat'iy zanjir — Desktop ↔ Server ↔ Agent ↔ Terminal (Bosqich 5)

Mijoz talabi (2026-11-29): «Desktop faqat server bilan, server agent bilan, agent terminal bilan bog'lanadi;
qaytishi — aksi. Ma'lumot shu zanjir bo'ylab almashadi.» Boshqa yo'l **yo'q**.

## 1. Rollar va ruxsat etilgan bog'lanishlar

| Qism | Qayerda | Bog'lanadi | Bog'lanmaydi |
|---|---|---|---|
| **Desktop** | asosiy kompyuter (hisob-kitob) | faqat **Server** (HTTP + SignalR) | terminal, agent |
| **Server** | docker (Postgres) | Desktop, Agent, Telefon | terminal |
| **Agent** | terminal tarmog'idagi qurilma (tray) | **Server** (HTTP + SignalR) va **Terminal** (ISAPI) | desktop, desktop bazasi |
| **Terminal** | Hikvision | faqat Agent | — |
| **Telefon (APK)** | qorovul | faqat **Server** (juftlash kodi → Bearer; davomat POST, xodimlar GET) | terminal, agent, desktop |

Oqibatlar: desktop va agent **bir mashinada bo'lsa ham** umumiy baza yo'q — agent o'z `agent.db`si bilan ishlaydi,
mutex/«agent rejimi» desktopdan olib tashlanadi (bu #5 «har ishga tushganda uzilgan» ildizi edi). Desktopdagi
terminal kodi (`FaceTerminalService`, `TerminalProbe`, `SettingsTerminalViewModel` → ISAPI) olib tashlanadi.

## 2. Oqimlar

**Oldinga (Desktop → Server → Agent → Terminal)**
1. Xodim qo'shildi/o'zgardi/o'chirildi → desktop `PUT /api/employees` (bor) → server `Nudge(Employees)` → agent
   `GET /api/employees?updatedSince` → terminalga `UpsertUser`/`DeleteUser` (tabel = employeeNo). Agent har xodim
   uchun terminal holatini (yuz bor/yo'q) biladi va serverga qaytaradi (quyida).
2. **Buyruqlar** (yangi): desktop → `POST /api/terminal/commands` → server navbatga yozadi, `Nudge(Commands)` → agent
   bajaradi → `POST /api/terminal/commands/{id}/result`. Turlari: `CaptureFace(employeeId)` (terminal kamerasi →
   JPEG natija), `UploadFace(employeeId, jpeg)` (desktopdan rasm), `DeleteUser(employeeId)`, `PushAll` (barcha
   xodimlarni qayta yozish), `SetMode(requireConfirm)`, `WipeUsers` (tozalash, Admin). Desktop natijani SignalR
   `Nudge(Commands)` orqali oladi va ko'rsatadi («bajarildi / xato»).

**Orqaga (Terminal → Agent → Server → Desktop)**
3. Davomat voqealari: agent `FetchFaceEvents` → `POST /api/attendance/events` (bor) → `Nudge(Events)` → desktop oladi.
4. Terminaldagi xodimlar importi: agent `UserInfo/Search` → serverda yo'q tabel → `PUT /api/employees` (agent
   kalit bilan ruxsat) → desktop oladi. Bor tabel → faqat «yuz bor» belgisi.
5. Terminal holati (yangi): agent har 60 s `PUT /api/terminal/status` — seriya, IP, model, ulangan/xato, oxirgi
   so'rov, terminaldagi xodim/yuz soni, yuzli tabellar ro'yxati → desktop «Terminal» sahifasida ko'rsatadi
   (faqat o'qish + buyruq tugmalari). Yuz rasmlari serverda saqlanadi (`EmployeeFace`, JPEG) — terminal almashsa
   `PushAll` yuzlarni ham qayta yozadi.

## 3. Contracts (faqat `oy`)

- `CallerKind.Agent` (server Auth); `JoinInstallation` so'roviga `Kind: Desktop|Agent` (ApiKey turi) — agent kaliti
  faqat: employees GET/PUT, events POST, commands GET/result, status PUT, hub.
- `TerminalCommandType { CaptureFace, UploadFace, DeleteUser, PushAll, SetMode, WipeUsers }`,
  `TerminalCommandDto(Id, Type, EmployeeId?, PayloadBase64?, CreatedAt, Status Pending|Running|Done|Failed, Error?,
  ResultBase64?, FinishedAt?)`, `TerminalStatusDto(Serial?, Address?, Model?, Online, Error?, LastPollAt?, UserCount,
  FacedTabels[], AgentName, AgentVersion, ReportedAt)`, `EmployeeFaceDto(EmployeeId, JpegBase64, UpdatedAt)`.
- `SyncTopic.Commands = 4`, `SyncTopic.Terminal = 5`. Routes: `/api/terminal/commands`, `/api/terminal/commands/{id}/result`,
  `/api/terminal/status`, `/api/employees/{id}/face`.
- Telefon DTO'lari o'zgarmaydi. Telefon allaqachon faqat server bilan ishlaydi (marshrutlar: PairDevice, Employees, Events, VoidEvent, Health) — terminal/agent/desktop bazasiga hech qanday murojaat yo'q (tekshirilgan 2026-11-29).

## 4. Ishlar va egalar

| Bosqich | Nima | Kim |
|---|---|---|
| A | Contracts (3-bo'lim) | `oy` |
| A | Server: `CallerKind.Agent`, JoinInstallation Kind, `TerminalCommands`/`TerminalStatus`/`EmployeeFaces` jadval + migratsiya, endpointlar, nudge'lar, agent kalit ruxsatlari, testlar | `oy-exe` |
| B | Agent: o'z `agent.db` (sozlama + kursor + kesh; `OYLIK_HOME\agent.db`), desktop bazasi/mutex **yo'q**; tsikl: employees pull → terminal upsert; events push; commands bajarish; status heartbeat; import. Tray «Sozlamalar…» (bor) Agent kalit bilan JOIN | `oy-agent` |
| C | Desktop: terminal ISAPI kodi olib tashlanadi; «Terminal» sahifasi = server holati + buyruqlar (yuz olish dialogi = `CaptureFace` + natija kutish ≤ 30 s, rasm yuklash = `UploadFace`); «agent rejimi»/mutex o'chiriladi; `--snapshot` yangilanadi | `oy-exe` |
| D | Uchidan-uchiga sinov: lokal docker server + agent (bu noutbuk, terminal 192.168.x) + desktop; `dotnet test` yashil | `oy` |
| E | Mijoz: asosiy kompyuter = server + desktop; terminal tarmog'idagi noutbuk = **faqat agent** (desktop o'chiriladi) | `oy` + `vs` |

Tartib: A → B va C parallel → D → E. #1–#5 (`reja-agent-terminal.md`) shu rejaga singadi: #2 agentning o'zi (bor),
#1 import (4-oqim), #3 QR LAN IP (desktop, qoladi), #4/#5 (desktop «agent rejimi» yo'qolgani bilan ildizi ketadi;
`Reset()` tuzatish qoladi).

## 5. Qoidalar

Pul `long`, vaqt UTC `DateTimeOffset`, UI matnlari `Strings.cs` (3 til), mijoz nomi/IP/parol repoga kirmaydi,
har bosqichda `dotnet test Oylik.sln` yashil, commit faqat `oy`. Voqea `Id` deterministik (terminal seriya + voqea) —
takror serverda rad etiladi; buyruqlar idempotent (`PushAll` qayta bajarilsa zarar yo'q).

## 6. Qarorlar (oy-agent savollariga, 2026-11-29)

1. **Keldi/Ketdi almashinuvi** (1-tanish Kelish, keyingisi Ketish; `requireConfirm=false`) — **agent** hal qiladi
   (terminal yonida, oflaynda ham to'g'ri); xodim bo'yicha kun holati `agent.db`da. Voqea `Id` =
   `DeterministicGuid("hik-event:{DeviceId(serial)}:{serialNo}")` (DeviceId = `hik-terminal:{serial}`; eski desktop importi
   (16.11) bilan bir xil — eski agentdan o'tishda tiklash importi takrorlamaydi), server takrorni rad etadi. Events DTO
   o'zgarmaydi; desktop
   tuzatishlari avvalgidek server orqali (`VoidEvent`).
2. **`agent.db`** — `src/Oylik.Data/Agent` ichida (Avalonia'siz, Core testlarida sinaladi): kichik EF/SQLite,
   `EnsureCreated` + `SchemaVersion` (kesh — yo'qolsa serverdan tiklanadi): sozlamalar (kalit-qiymat, sirlar DPAPI),
   kursorlar, xodim keshi, voqea outbox, buyruq jurnali. `PayrollService`ga bog'lanmaydi.
3. **Agent kalit cheklovi** (server): `PUT /api/employees` Agent kalit bilan faqat **yangi** tabel yaratadi; mavjud
   xodimning ism/faollik/sozlamasini o'zgartira olmaydi (server e'tiborsiz qoldiradi va javobda `Skipped` qaytaradi).
4. **Buyruqlar yetkazilishi**: `Nudge(Commands)` + agentda alohida qisqa polling (5 s, faqat Pending bor yoki hub
   uzilgan bo'lsa). Desktopda `CaptureFace` kutish **60 s**.
5. **O'tish tartibi** (build sinmasin): `AgentLock`/`AgentRealtimeFile` fayllari B da **qoladi**, toki oy-exe C da
   desktopdagi ishlatuvchi joylarni (SyncService «agent rejimi», `_agentRunning`) olib tashlab xabar bermaguncha;
   so'ng oy-agent ularni va eski AgentTests'ni o'chiradi.

## 7. Deploy eslatmalari (E)

- Desktop migratsiyasi `RemoveTerminalSettings` eski terminal URL/parolini desktop bazasidan o'chiradi — agent ularni
  ko'chirmaydi: yangilashda terminal manzili va paroli **agent «Sozlamalar…»** oynasiga qayta kiritiladi (bir marta).
- Agent kaliti yangi tur (`ClientKind.Agent`): agent **JOIN** bilan o'z kalitini oladi (desktop kaliti ishlatilmaydi).
- Server: migratsiya `TerminalCommands` (PG) — `docker compose up -d --build` da avtomatik; D da lokal PG'da sinaladi.
- Terminal tarmog'idagi noutbukdan desktop olib tashlanadi (faqat `Oylik.Agent.exe` + Startup yorlig'i).
