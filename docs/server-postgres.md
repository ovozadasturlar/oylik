# Oylik server: PostgreSQL bazasi

Prod'da server (`src/Oylik.Server`) **PostgreSQL**'da ishlaydi. Desktop va agent bazasi (`Oylik.Data`) avvalgidek SQLite'da qoladi. Bu hujjat faqat serverga tegishli.

| Sozlama | Qiymat |
|---|---|
| `Oylik:Database` (env `Oylik__Database`) | `postgres` (default) yoki `sqlite` (faqat testlar va lokal sinov uchun) |
| `ConnectionStrings:Oylik` (env `ConnectionStrings__Oylik`) | PostgreSQL ulanish satri. Postgres rejimida berilmasa, server aniq xato bilan to'xtaydi. |

Migratsiyalar (`src/Oylik.Server/Migrations`) PostgreSQL uchun yozilgan. Ular **server ishga tushganda avtomatik** qo'llanadi (`MigrateAsync`). SQLite rejimida sxema modeldan yaratiladi (`EnsureCreated`), migratsiyalar ishlatilmaydi.

## 1. Standart: `docker compose up` (PostgreSQL compose ichida)

Toza kompyuterda server bitta buyruq bilan ishga tushadi. `docker-compose.yml` o'zi ikki servisni ko'taradi:

- `db` — `postgres:16-alpine`. Ma'lumot `oylik-pgdata` volume'ida saqlanadi.
  - `db` host portiga **chiqmaydi**: kompyuterdagi boshqa PostgreSQL bilan (masalan 5432-portda) to'qnashmaydi.
  - Server unga faqat compose ichki tarmog'idan, `db:5432` orqali ulanadi.
- `oylik-server` — `db` sog'lom bo'lishini kutib ishga tushadi (healthcheck) va host'ning 5000-portida ochiladi.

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

**Mavjud o'rnatmani yangilash (compose'ni almashtirmang):** `db` tasvir versiyasi (`postgres:16-alpine`) ma'lumot jildiga bog'langan — jildi boshqa major versiya (masalan 17) bilan yaratilgan o'rnatmada repodagi compose'ni ildizga qo'yish `db`ni qayta yaratib ishga tushirmaydi. Yangilashda o'z compose faylingizga faqat `image: oylik-server:${OYLIK_VERSION:?}` (yoki aniq teg) va `Server__LanPort: ${OYLIK_PORT:-5000}` qatorlarini qo'shing, keyin `docker compose up -d --no-deps oylik-server` (`--no-deps` — `db` qayta yaratilmasin). Tasvir `docker load` bilan kelgan bo'lsa teg compose'dagi bilan bir xil bo'lsin.

**Zaxira nusxa:**

```powershell
docker compose -f src/Oylik.Server/docker-compose.yml exec db pg_dump -U oylik oylik > oylik-server.sql
```

Oy yopish zaxirasi — `pg_dump` jadvali bo'yicha (kunlik + boshqa joyga nusxa): server oy yopishdan oldin alohida nusxa olmaydi
(desktopdagi R6 `.db` nusxasi o'rnida); xato yopilgan oy R8 bilan qayta ochiladi.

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
OYLIK_DB_CONNECTION=Host=host.docker.internal;Port=5432;Database=oylik;Username=oylik;Password=<parol>
```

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
```

- `list` — o'rnatmalar: Id, nom, yaratilgan sana, xodim/voqea/oy/hisob soni, kalitlar (desktop/agent). Xodim ismlari chiqmaydi.
- `reset-password` — `admin` hisobi yo'q bo'lsa yaratadi, bor bo'lsa yangi parol beradi va faollashtiradi; admin sessiyalari
  yopiladi. Parol faqat konsolga chiqadi — foydalanuvchiga og'zaki/ekranda beriladi, hech qayerga yozilmaydi.
- `join-code` — 6 xonali kod (10 daqiqa, bir martalik); tur (`desktop`/`agent`) kodga yoziladi, boshqa turdagi mashina u bilan
  ulana olmaydi (`JOIN_KIND_MISMATCH`).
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
docker run -d --rm --name oylik-pg-test -p 127.0.0.1:55433:5432 -e POSTGRES_USER=oylik_test -e POSTGRES_PASSWORD=<vaqtinchalik> postgres:17-alpine
$env:OYLIK_TEST_PG = "Host=127.0.0.1;Port=55433;Database=postgres;Username=oylik_test;Password=<vaqtinchalik>"
dotnet test tests/Oylik.Server.Tests --filter FullyQualifiedName~Postgres   # PostgresTests + PostgresMigrationTests
docker stop oylik-pg-test   # --rm: konteyner va anonim volume o'chadi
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
