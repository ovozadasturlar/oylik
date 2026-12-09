# Oylik server: PostgreSQL bazasi

Prod'da server (`src/Oylik.Server`) **PostgreSQL**'da ishlaydi. Desktop va agent bazasi (`Oylik.Data`) avvalgidek SQLite'da qoladi. Bu hujjat faqat serverga tegishli.

| Sozlama | Qiymat |
|---|---|
| `Oylik:Database` (env `Oylik__Database`) | `postgres` (default) yoki `sqlite` (faqat testlar va lokal sinov uchun) |
| `ConnectionStrings:Oylik` (env `ConnectionStrings__Oylik`) | PostgreSQL ulanish satri. Postgres rejimida berilmasa, server aniq xato bilan to'xtaydi. |

Migratsiyalar (`src/Oylik.Server/Migrations`) PostgreSQL uchun yozilgan. Ular **server ishga tushganda avtomatik** qo'llanadi (`MigrateAsync`). SQLite rejimida sxema modeldan yaratiladi (`EnsureCreated`), migratsiyalar ishlatilmaydi.

## 1. Standart: `docker compose up` (PostgreSQL compose ichida)

Toza kompyuterda server bitta buyruq bilan ishga tushadi. `docker-compose.yml` o'zi ikki servisni ko'taradi:

- `db` — sukut `postgres:17.12-alpine`; tasvir `.env` dagi `OYLIK_PG_IMAGE` bilan tanlanadi, major jilddagi baza bilan bir xil
  bo'lishi shart (pastda «Tasvirni tanlash»). Ma'lumot `oylik-pgdata` volume'ida saqlanadi.
  - `db` host portiga **chiqmaydi**: kompyuterdagi boshqa PostgreSQL bilan (masalan 5432-portda) to'qnashmaydi.
  - Server unga faqat compose ichki tarmog'idan, `db:5432` orqali ulanadi.
- `oylik-server` — `db` sog'lom bo'lishini kutib ishga tushadi (healthcheck) va host'ning 5000-portida ochiladi. Root'siz ishlaydi,
  o'z sog'liq tekshiruvi bor (pastda «Tasvir: root'siz, sog'liq, parol»).

1. `src/Oylik.Server/.env.example` faylidan `src/Oylik.Server/.env` nusxasini oling va qiymatlarni to'ldiring. `.env` fayli `.gitignore` da, repoga tushmaydi.

   ```
   OYLIK_REGISTRATION_KEY=<uzun tasodifiy kalit>
   OYLIK_DB_PASSWORD=<uzun tasodifiy parol>
   ```

   - Ixtiyoriy: `OYLIK_PORT` (default 5000) va `OYLIK_CONTAINER_NAME` (default `oylik-server`).
     `OYLIK_PORT` konteynerga `Server__LanPort` sifatida ham beriladi — u `/api/health` javobidagi `lanPort`. Klient lokal
     tarmoqda serverni shu port bo'yicha qidiradi (TZ 6.1 «Manzilni o'zi topish»).
   - Bo'sh `OYLIK_DB_PASSWORD` bilan `db` ishga tushmaydi, server ham uni kutib qoladi.
   - Parol `db` birinchi marta ishga tushganda o'rnatiladi. Keyin `.env` da o'zgartirish yetmaydi: PostgreSQL ichida `ALTER ROLE oylik PASSWORD ...` ham kerak.

2. Repo ildizidan ishga tushiring:

   ```powershell
   docker compose -f src/Oylik.Server/docker-compose.yml up -d --build
   ```

   Migratsiya server ishga tushganda avtomatik qo'llanadi.

**Tasvir: root'siz, sog'liq, parol (3h).**

- **Teglar qotirilgan:** `mcr.microsoft.com/dotnet/sdk:10.0.404-noble`, `aspnet:10.0.15-noble` (Dockerfile), `postgres:17.12-alpine`
  (compose sukuti). Suzuvchi teg (`10.0`, `17-alpine`, `latest`) ishlatilmaydi — bir xil build har safar bir xil tasvir. Yangilash:
  .NET patch — Dockerfile'da `aspnet` tegi va o'sha oydagi `sdk` tegi, so'ng build va sinov; PG minor (o'sha major ichida) —
  `OYLIK_PG_IMAGE` (yoki sukut) tegini almashtirib `docker compose pull db` va `docker compose up -d db` (jild o'sha, dump kerak
  emas). `DockerfileTests` teglar aniqligini, PG tasviri faqat `OYLIK_PG_IMAGE` orqali tanlanishini (sukut — 17) va `.env.example`
  dagi namuna aniq teg ekanini tekshiradi.
- **Root'siz:** server `app` foydalanuvchisi (UID 1654, aspnet tasviridan) bilan ishlaydi, port 5000 (1024 dan katta). Server diskka
  yozmaydi — ma'lumot faqat PostgreSQL'da, server konteyneriga volume ulanmaydi, `/app` faqat o'qiladi. Shuning uchun eski (root)
  o'rnatmadan yangilashda `chown` kerak emas. Sinovda eski root tasvir + PG 16.14 jildi → yangi tasvir + 16.16: Server ID o'sha,
  `admin list` (`docker exec`, endi `app` nomidan) ishlaydi, logda ruxsat xatosi yo'q. O'z compose'ingizda eski SQLite `oylik-data`
  jildi hali ulangan bo'lsa — u ishlatilmaydi, egaligi muhim emas. Diagnostika uchun root kerak bo'lsa: `docker exec -u 0 …`.
- **Sog'liq tekshiruvi** tasvirning o'zida (curl'siz — bash `/dev/tcp`): har 30 s `GET /api/health`, javob 200 va `"status":"ok"`
  bo'lsa sog'lom; birinchi 60 s (migratsiya) hisobga olinmaydi. `docker ps` da `(healthy)`, yoki
  `docker inspect --format "{{.State.Health.Status}}" oylik-server`.
- **Parol ulanish satrida emas:** server konteyneriga `PGPASSWORD` env sifatida beriladi (`OYLIK_DB_PASSWORD` dan), satr parolsiz —
  parolda `;` va `=` bo'lishi mumkin. `.env` da `$` bo'lsa qiymat bitta tirnoqqa olinadi: `OYLIK_DB_PASSWORD='...'`. Satrida
  `Password=...` bo'lgan eski compose ham ishlayveradi (satr `PGPASSWORD` dan ustun).

**PostgreSQL tasvirini tanlash (`OYLIK_PG_IMAGE`, 3h-2).** `db` tasvirining major versiyasi jilddagi baza bilan bir xil bo'lishi
shart: PostgreSQL boshqa major yaratgan jildni ochmaydi (`db` ishga tushmaydi, logda «database files are incompatible with server»).

- Yangi o'rnatma va mavjud 17 bazasi — `OYLIK_PG_IMAGE` yozilmaydi, sukut `postgres:17.12-alpine`.
- **Eski 16 jildli o'rnatma** (dev/sinov kompyuterlari) yangi compose bilan ishga tushmaydi. `db` «database files are incompatible
  with server» deb to'xtaydi (`restart` tufayli qayta-qayta urinadi, `unhealthy`; server uni kutib qoladi). Ma'lumot jildda
  qoladi va yo'qolmaydi. Ikki yo'l bor:
  - dump → 17 → restore (§7);
  - vaqtincha `.env` da `OYLIK_PG_IMAGE=postgres:16.16-alpine`.
- Faqat aniq teg (`<major>.<minor>-alpine`). `latest`, `17`, `17-alpine` yozilmaydi: keyingi `pull` boshqa major olib kelsa, baza
  ochilmay qoladi.
- Jilddagi baza major'i (konteyner to'xtagan bo'lsa ham; `<loyiha>` — compose loyiha nomi, `docker volume ls` da ko'rinadi):

  ```powershell
  docker run --rm -v <loyiha>_oylik-pgdata:/d:ro postgres:17.12-alpine cat /d/PG_VERSION
  ```

- Tanlangan tasvirni tekshirish (faqat tasvirlar chiqadi — `config` ning to'liq chiqishida `.env` qiymatlari ham bo'ladi, uni
  ulashmang):

  ```powershell
  docker compose -f src/Oylik.Server/docker-compose.yml config --images
  ```

- Major o'tishi (16 → 17) — tegni almashtirish emas, dump → restore (§7).
- **18 ga o'tishda jild yo'li `/var/lib/postgresql` bo'ladi** (`/var/lib/postgresql/data` emas). 18 tasvirlari ma'lumotni
  `/var/lib/postgresql/<major>/docker` ga yozadi — `…/data` ga ulangan jild ishlatilmaydi (ma'lumot jildga tushmaydi yoki `db`
  ishga tushmaydi). Shuning uchun compose'dagi mount ham o'zgaradi (`- oylik-pgdata18:/var/lib/postgresql`), ma'lumot esa §7 dagidek dump → restore bilan ko'chiriladi.
  Hozir faqat 17 (sukut) va vaqtincha 16 ishlatiladi.

**Mavjud o'rnatmani yangilash (compose'ni almashtirmang):** `db` tasvirining major versiyasi (`postgres:17.x-alpine`) ma'lumot jildiga bog'langan — jildi boshqa major versiya (masalan eski 16) bilan yaratilgan o'rnatmada repodagi compose'ni ildizga qo'yish (`OYLIK_PG_IMAGE` jild major'iga moslanmagan bo'lsa) `db`ni qayta yaratib ishga tushirmaydi. Yangilashda o'z compose faylingizga faqat `image: oylik-server:${OYLIK_VERSION:?}` (yoki aniq teg) va `Server__LanPort: ${OYLIK_PORT:-5000}` qatorlarini qo'shing, keyin `docker compose up -d --no-deps oylik-server` (`--no-deps` — `db` qayta yaratilmasin). Tasvir `docker load` bilan kelgan bo'lsa teg compose'dagi bilan bir xil bo'lsin. Repodagi compose ishlatilsa ham — `db` major'i mavjud jildniki bilan bir xil bo'lsin (17 — sukut, 16 — `OYLIK_PG_IMAGE`); loyiha nomi (`-p` yoki papka nomi) avvalgisi bilan bir xil bo'lmasa compose yangi, bo'sh jild yaratadi va server **yangi Server ID** bilan ishga tushadi.

**Zaxira nusxa:**

```powershell
docker compose -f src/Oylik.Server/docker-compose.yml exec db pg_dump -U oylik oylik > oylik-server.sql
```

Oy yopish zaxirasi — `pg_dump` jadvali bo'yicha (kunlik + boshqa joyga nusxa): server oy yopishdan oldin alohida nusxa olmaydi
(desktopdagi R6 `.db` nusxasi o'rnida); xato yopilgan oy R8 bilan qayta ochiladi.

Tiklash — zaxira olingan bazaning major'idagi `db` ga (yoki §7 dagi kabi yangiroq major'ga). Eskiroq major'ga tiklanmaydi: masalan
17 dump'i 16 da o'qilmasligi mumkin. Tiklashni oldindan sinash ham shu major'da (§5).

`down -v` buyrug'i `oylik-pgdata` volume'ini, ya'ni barcha ma'lumotni **o'chiradi**. Prod'da faqat `down` ishlating.

## 2. Muqobil: mavjud tashqi PostgreSQL (`docker-compose.external-pg.yml`)

Bu rejimda `db` servisi o'chiq turadi: u profilda, shuning uchun ishga tushmaydi. Server tashqi PostgreSQL'dagi alohida `oylik` bazasiga ulanadi.

**2.1. Baza va user yaratish.** Tashqi PostgreSQL'da superuser bilan bajaring. Boshqa dasturning bazasiga tegilmaydi. Parolni faqat `.env` ga yozing.

```sql
CREATE ROLE oylik LOGIN PASSWORD '<kuchli-parol>';
CREATE DATABASE oylik OWNER oylik ENCODING 'UTF8' TEMPLATE template0;
REVOKE ALL ON DATABASE oylik FROM PUBLIC;
-- PostgreSQL 15+: public sxemasi egasi — oylik (migratsiyalar jadval yarata olsin)
\c oylik
ALTER SCHEMA public OWNER TO oylik;
```

PostgreSQL docker konteynerda bo'lsa, `psql` ni shu konteyner ichida ishga tushiring: `docker exec -it <pg-konteyner> psql -U <superuser>`.

**2.2. `.env` ga ulanish satri.**

```
OYLIK_REGISTRATION_KEY=<maxfiy kalit>
OYLIK_DB_CONNECTION=Host=host.docker.internal;Port=5432;Database=oylik;Username=oylik;Maximum Pool Size=50
OYLIK_DB_PASSWORD=<oylik roli paroli>
```

`Maximum Pool Size=50` — server ulanishlar hovuzi PostgreSQL `max_connections` (sukut 100; boshqa ilovalar ham shu PG'ni
ishlatsa — ularning ulanishlari bilan birga) dan oshmasin: oshsa bir vaqtdagi ko'p so'rov `53300 too many clients` → 500 beradi,
chegara bo'lsa so'rovlar hovuzda navbat kutadi. Tekshiruv: `docker exec <pg-konteyner> psql -U <superuser> -tAc "show max_connections"`.

Parol ulanish satriga yozilmaydi — asosiy compose uni server konteyneriga `PGPASSWORD` qilib beradi (parolda `;` bo'lsa satr
buzilmasin). Eski `.env` dagi `...;Password=<parol>` ham ishlaydi.

`Host` qiymati PostgreSQL qayerda turganiga bog'liq:

- **PostgreSQL host'da port ochgan bo'lsa** (masalan `0.0.0.0:5432->5432`): `Host=host.docker.internal`. Override `extra_hosts: host-gateway` qo'shadi, shuning uchun bu Linux Docker'da ham ishlaydi.
- **PostgreSQL boshqa compose'ning network'ida bo'lsa:**
  1. Network nomini aniqlang: `docker inspect <pg-konteyner> --format "{{range $k,$v := .NetworkSettings.Networks}}{{$k}} {{end}}"`.
  2. Ulanish satriga `Host=<pg-konteyner yoki servis nomi>` yozing.
  3. Override faylidagi `networks` bloklarini izohdan chiqaring.
  4. `.env` ga `OYLIK_PG_NETWORK=<network-nomi>` ni yozing.

  Oylik konteyneri o'sha network'ga faqat qo'shiladi: PostgreSQL konteyneri, uning volume'i va sozlamalari o'zgarmaydi.

**2.3. Ishga tushirish.**

```powershell
docker compose -f src/Oylik.Server/docker-compose.yml -f src/Oylik.Server/docker-compose.external-pg.yml up -d --build
```

## 3. Tekshirish

```powershell
docker logs oylik-server --tail 20     # "Baza: Postgres · Server ID: …" — migratsiya o'tdi
curl http://127.0.0.1:5000/api/health  # {"status":"ok",...,"serverId":"…","lanPort":5000}
docker inspect --format "{{.State.Health.Status}}" oylik-server   # healthy (birinchi 60 s — starting)
docker exec oylik-server id            # uid=1654(app) — root emas
```

**Server ID** (TZ 6.1): server birinchi ishga tushganda bitta GUID yaratadi va uni bazada (`ServerIdentities` jadvali)
saqlaydi. ID `/api/health` javobida (`serverId`) va logda ko'rinadi. Desktop, agent va telefon birinchi muvaffaqiyatli
ulanishda shu ID'ni eslab qoladi. Keyin boshqa ID qaytargan manzilga kalit, kod va voqea yuborilmaydi: lokal va global
manzil bir xil serverga tegishli bo'lishi kerak. ID bazada saqlangani uchun baza zaxiradan tiklansa yoki server boshqa
kompyuterga ko'chirilsa, u o'sha server bo'lib qoladi. Baza yangidan yaratilsa, ID ham yangi bo'ladi: klientlar «Shu
serverga o'tilsinmi?» deb so'raydi va qayta ro'yxatdan o'tish kerak bo'ladi. Ma'lumotni saqlab qolish uchun bazani
zaxiradan tiklang (pastdagi «Tiklash» bo'limiga qarang).

Bazada `__EFMigrationsHistory`, `Installations`, `ApiKeys`, `Employees`, `Events` va boshqa jadvallar paydo bo'ladi.

Eski SQLite `oylik-data` docker volume'i endi ishlatilmaydi. Prod'da ko'chiriladigan ma'lumot bo'lmagani uchun uni `docker volume rm` bilan o'chirish mumkin.

## 4. Tiklash va operator buyruqlari (B4, 0.3.0 dan)

Desktop hech narsa saqlamaydi — kompyuter yo'qolsa yoki almashtirilsa, ma'lumot serverda qoladi. Yangi kompyuter odatda
**Admin yaratgan ulanish kodi** bilan qo'shiladi: Sozlamalar → «Ulanish kodi» → «Kompyuter uchun kod» → yangi `Oylik.exe` →
«Mavjud o'rnatmaga ulanish». Eski kompyuter kaliti — Sozlamalar → «Kompyuterlar» → «Bekor qilish».

Hech bir Admin kira olmasa (parol unutilgan, birinchi yangi kompyuter) — **faqat server operatori**, server kompyuterida,
ishlab turgan konteyner ichida (veb-server to'xtamaydi, migratsiya qayta qo'llanmaydi; har amal `AuditLog` ga
`server-cli` nomi bilan yoziladi):

```powershell
docker exec <konteyner> dotnet Oylik.Server.dll admin list
docker exec <konteyner> dotnet Oylik.Server.dll admin reset-password --installation <o'rnatma Id>
docker exec <konteyner> dotnet Oylik.Server.dll admin join-code --installation <o'rnatma Id> --kind desktop   # yoki agent
docker exec <konteyner> dotnet Oylik.Server.dll admin revoke-keys --installation <o'rnatma Id> --dry-run         # 0.3.5
```

- `list` — o'rnatmalar: Id, nom, yaratilgan sana, xodim/voqea/oy/hisob soni, kalitlar (desktop/agent), 0.3.5: faol telefonlar soni va
  agent kalitining oxirgi ko'rinishi (UTC). Xodim ismlari chiqmaydi.
- `reset-password` — `admin` hisobi yo'q bo'lsa yaratadi, bor bo'lsa yangi parol beradi va faollashtiradi; admin sessiyalari
  yopiladi. Parol faqat konsolga chiqadi — foydalanuvchiga og'zaki/ekranda beriladi, hech qayerga yozilmaydi.
- `join-code` — 6 xonali kod (10 daqiqa, bir martalik); tur (`desktop`/`agent`) kodga yoziladi, boshqa turdagi mashina u bilan
  ulana olmaydi (`JOIN_KIND_MISMATCH`).
- `revoke-keys` (0.3.5) — o'rnatmaning barcha faol kalitlari (desktop, agent), telefon tokenlari, ochiq sessiyalari va ishlatilmagan
  ulanish/bog'lash kodlari bekor qilinadi (audit `cli`; chiqishda faqat sonlar; boshqa o'rnatmaga tegilmaydi; noma'lum Id — xato
  kodi). `--dry-run` — faqat sanaydi. Eski o'rnatmani yopish uchun (`docs/toza-ornatish.md`); o'rnatma o'chirilmaydi.
- Noto'g'ri foydalanish — chiqish kodi 2 va yordam matni, hech narsa o'zgarmaydi.

**Ro'yxatdan o'tish kaliti** (`OYLIK_REGISTRATION_KEY`) faqat YANGI o'rnatma yaratadi: mavjud o'rnatma Id'si bilan qayta
ro'yxat → `409` (audit, kalit berilmaydi); `POST /api/v2/admin/bootstrap` faqat birorta hisob yo'q o'rnatmada ishlaydi. Kalit
mijoz xodimiga aytilmaydi. Agent bazasini tiklash — `docs/agent.md` → «Tiklash».

Bosqich 7 gacha bo'lgan tiklash (Sozlamalar → «Mavjud o'rnatma ID (tiklash)» + ro'yxat kaliti) endi ishlamaydi.

**Yuzlar:** agent terminaldagi xodim yuzini (`HikTerminalClient.DownloadFaceAsync`) serverga yoza oladi
(`PUT /api/employees/{id}/face`, agent kaliti). Bu faqat serverda shu xodim yuzi **yo'q** bo'lsa ishlaydi. Yuz bor bo'lsa,
ustiga yozilmaydi: javob 200 va unda serverdagi mavjud yuz qaytadi (`UpdatedAt` o'zgarmaydi). Desktop avvalgidek ustiga yozadi.

## 5. Dasturchi uchun

Yangi migratsiya qo'shish (`dotnet ef` PostgreSQL migratsiyasi chiqaradi, bunda bazaga ulanilmaydi):

```powershell
dotnet ef migrations add <Name> -p src/Oylik.Server -s src/Oylik.Server
```

`dotnet ef database update` kabi bazaga ulanadigan buyruqlar uchun ulanish satri `OYLIK_DESIGN_PG` env'dan olinadi:

```powershell
$env:OYLIK_DESIGN_PG = "Host=localhost;Port=5432;Database=oylik;Username=oylik;Password=<parol>"
```

Testlar:

- `tests/Oylik.Server.Tests` SQLite'da ishlaydi (`Oylik:Database=sqlite`), Docker kerak emas.
- PostgreSQL integratsiya testi (`PostgresTests`) faqat `OYLIK_TEST_PG` berilganda ishlaydi, aks holda Skipped bo'ladi.
- Bu test har safar vaqtinchalik baza yaratadi va oxirida o'chiradi, shuning uchun `CREATE DATABASE` huquqi kerak.
- Mavjud bazalardan alohida, vaqtinchalik konteyner bilan ishga tushirish mumkin:

```powershell
docker run -d --rm --name oylik-pg-test -p 127.0.0.1:55433:5432 -e POSTGRES_USER=oylik_test -e POSTGRES_PASSWORD=<vaqtinchalik> postgres:17.12-alpine
$env:OYLIK_TEST_PG = "Host=127.0.0.1;Port=55433;Database=postgres;Username=oylik_test;Password=<vaqtinchalik>"
dotnet test tests/Oylik.Server.Tests --filter FullyQualifiedName~Postgres   # PostgresTests + PostgresMigrationTests
docker stop oylik-pg-test   # --rm: konteyner va anonim volume o'chadi
```

**Mashq mijoz bazasi major'ida.** Mijoz bazasi bilan bog'liq har qanday mashq — dump'ni tiklash, migratsiyani yoki §7 o'tishini
sinash — mijozdagi bilan bir xil major tasvirda qilinadi (hozir mijoz bazasi 17 — `postgres:17.12-alpine`: yuqoridagi buyruqda va
scratch compose sukutida shu; boshqa major faqat `OYLIK_PG_IMAGE` bilan). Boshqa major'da o'tgan mashq mijozdagi natijani
kafolatlamaydi.
Scratch compose — alohida loyiha nomi, port va konteyner nomi bilan (mavjud `oylik-server` / `oylik-pgdata` ga tegmasin):

```powershell
# scratch.env: OYLIK_REGISTRATION_KEY, OYLIK_DB_PASSWORD (vaqtinchalik), OYLIK_PORT=55440,
#              OYLIK_CONTAINER_NAME=oylik-mashq-server, OYLIK_VERSION=<sinaladigan tasvir tegi>
#              (OYLIK_PG_IMAGE yozilmaydi — sukut 17.12, mijozdagi bilan bir xil)
docker compose -p oylik-mashq --env-file scratch.env -f src/Oylik.Server/docker-compose.yml up -d --no-build
docker compose -p oylik-mashq --env-file scratch.env -f src/Oylik.Server/docker-compose.yml down -v   # mashqdan keyin
```

## 6. Migratsiya `EventsOccurredAtTimestamptz` (2026-12): `Events.OccurredAt` matn → `timestamptz`

Avval `Events.OccurredAt` matn edi (`DateTimeOffset.ToString("O")`, ikki format: `…+00:00` va `…+05:00`) — bazada matn
bo'yicha saralash/filtr vaqt bo'yicha emas. Endi ustun `timestamptz` (UTC), asl offset — yangi `OccurredOffsetMinutes`
(smallint) ustunida; API (DTO) avvalgidek offset bilan qaytaradi. `ReceivedAt`, `VoidedAt` (va boshqa vaqtlar) avvaldan
`bigint` UTC ticks — o'zgarmaydi. Desktop/agent/telefon ISO 8601 yuborishda davom etadi.

Server konteyneri yangilanganda migratsiya o'zi qo'llanadi (`MigrateAsync`). Qo'lda tekshirish yoki qo'llash kerak bo'lsa
(avval `pg_dump`!), migratsiya bilan bir xil SQL:

```sql
BEGIN;
ALTER TABLE "Events" ADD "OccurredOffsetMinutes" smallint NOT NULL DEFAULT 0;
UPDATE "Events" SET "OccurredOffsetMinutes" =
    (CASE WHEN substring("OccurredAt" from '([+-])\d{2}:\d{2}$') = '-' THEN -1 ELSE 1 END)
    * (COALESCE(substring("OccurredAt" from '[+-](\d{2}):\d{2}$')::int, 0) * 60
       + COALESCE(substring("OccurredAt" from '[+-]\d{2}:(\d{2})$')::int, 0));
ALTER TABLE "Events" ALTER COLUMN "OccurredAt" TYPE timestamp with time zone USING "OccurredAt"::timestamptz;
-- (EF orqali qo'llanganda __EFMigrationsHistory ga qator ham yoziladi; qo'lda qo'llansa — o'sha qatorni ham qo'shing)
COMMIT;
```

Tekshirish (qator soni o'zgarmaydi, vaqt bo'yicha saralanadi):

```sql
SELECT count(*) FROM "Events";
SELECT "Seq", "OccurredAt", "OccurredOffsetMinutes" FROM "Events" ORDER BY "OccurredAt" LIMIT 20;
```

Sinov: `PostgresMigrationTests` — 16.11 dumpi tuzilmasida (Initial) ikki formatdagi eski qatorlar → oxirgi migratsiya:
qatorlar saqlanadi, offset qaytadi, saralash haqiqiy vaqt bo'yicha, orqaga (`Down`) — avvalgi matn.

## 7. PostgreSQL 16 → 17 (dump → restore)

Mijoz bazasi allaqachon 17 da; bu bo'lim — eski 16 jildli o'rnatmalar (dev/sinov kompyuterlari) uchun. `db` tasviri jild
major'iga bog'langan (§1 «Tasvirni tanlash»): 16 jildini 17 ocha olmaydi (tegni almashtirish yetmaydi — `db` ishga tushmaydi).
17 ga o'tish — faqat dump → yangi jild → restore. Kelgusi major o'tishlari (masalan 17 → 18) oldidan mashq — §5 dagidek scratch
loyihada, mijoz dump'ining nusxasi bilan, mijozdagi manba va maqsad major'larida. Eski jild o'chirilmaydi — muammo bo'lsa `.env`
va compose'ni qaytarib, avvalgi holatga qaytiladi. Server to'xtagan paytda agentlar tanishlarni outbox'da saqlaydi, server qaytgach yuboradi.

Quyidagi buyruqlar sinab ko'rilgan (16.16 → 17.12: Server ID va qatorlar soni saqlandi). Ular repo ildizidan, PowerShell'da
ishlaydi; o'z compose faylingiz bo'lsa, `-f` yo'lini almashtiring:

```powershell
function dc { docker compose -f src/Oylik.Server/docker-compose.yml @args }
```

0. **Holat o'lchovi** — keyin solishtirish uchun. `dc exec db psql -U oylik -d oylik` ichida:

   ```sql
   SELECT (SELECT count(*) FROM "Installations") AS installations, (SELECT count(*) FROM "Employees") AS employees,
          (SELECT count(*) FROM "Events") AS events, (SELECT "ServerId" FROM "ServerIdentities") AS server_id;
   ```

1. **Server to'xtaydi, dump olinadi.** Eski `db` (16) ishlab turishi kerak — yangi compose bilan `.env` da vaqtincha
   `OYLIK_PG_IMAGE=postgres:16.16-alpine`. Dump konteyner ichida faylga yoziladi, so'ng tashqariga ko'chiriladi. Shell orqali `>`
   bilan olinmaydi: Windows PowerShell 5.1 ikkilik faylni buzadi.

   ```powershell
   dc stop oylik-server
   dc exec db pg_dump -U oylik -Fc -f /tmp/oylik-16.dump oylik
   dc cp db:/tmp/oylik-16.dump .\oylik-16.dump
   ```

   `oylik-16.dump` ni boshqa joyga ham nusxalang.

2. **`.env` va compose'da `db`:**
   - `.env` dan `OYLIK_PG_IMAGE` olib tashlanadi (sukut `postgres:17.12-alpine`) — compose'dagi `image:` qatori o'zgarmaydi.
   - Jild nomi yangi (compose'da): `- oylik-pgdata17:/var/lib/postgresql/data`, pastdagi `volumes:` ga ham `oylik-pgdata17:`.
   - `oylik-pgdata` ni o'chirmang.

3. **Faqat `db` ishga tushadi.** Yangi bo'sh 17 klasteri `oylik` roli va bazasi bilan, `.env` paroli bilan yaratiladi. So'ng
   restore:

   ```powershell
   dc up -d db
   dc cp .\oylik-16.dump db:/tmp/oylik-16.dump
   dc exec db pg_restore -U oylik -d oylik --no-owner --role=oylik --exit-on-error --single-transaction /tmp/oylik-16.dump
   ```

   **Server shu qadamdan oldin ishga tushirilmasin.** Bo'sh bazada u migratsiyani qo'llab, **yangi Server ID** yaratadi: klientlar
   uni «boshqa server» deb biladi, restore esa mavjud jadvallarga to'qnashadi. Shunday bo'lib qolsa:
   - `dc stop oylik-server`, `dc rm -sf db`, `docker volume rm <loyiha>_oylik-pgdata17`;
   - 3-qadamni qaytadan bajaring.

4. **Tekshirish va server.**
   - 0-qadamdagi so'rovni qaytaring: sonlar va `server_id` bir xil bo'lsin.
   - So'ng `dc up -d oylik-server`.
   - `/api/health` da `serverId` avvalgisi bilan bir xil, `docker inspect … Health.Status` = `healthy`.

5. **Qaytish (kerak bo'lsa).** `.env` da yana `OYLIK_PG_IMAGE=postgres:16.16-alpine`, compose'da jildni `oylik-pgdata` ga
   qaytarib, `dc up -d`. 17 da yozilgan yangi ma'lumot eski
   jildda yo'q. Hammasi tekshirilgach (bir necha kun), eski jild o'chiriladi: `docker volume rm <loyiha>_oylik-pgdata`.
