# Oylik

Avval `docs/TZ.md` ni o'qi. Qoidalar (4-bo'lim: R, A, H) o'zgartirilmaydi — savol bo'lsa so'ra.

- Build: `dotnet build Oylik.sln` · Test: `dotnet test Oylik.sln`
- Migratsiya: `dotnet tool restore` keyin `dotnet ef migrations add <Name> -p src/Oylik.Data -s src/Oylik.Data --context OylikDbContext` (Data'da ikkita DbContext bor: desktop `OylikDbContext` va agent `agent.db`; agentniki migratsiyasiz — EnsureCreated+SchemaVersion)
- Pul — `long` (so'm), Kun — `decimal`, vaqt — `DateTimeOffset` (UTC saqlanadi).
- UI matnlari: desktop — `src/Oylik.Desktop/Resources/Strings.cs`, agent — `src/Oylik.Agent/Resources/AgentStrings.cs` (3 til, alohida; arxitektura testi desktop↔agent chegarasini tekshiradi).
- Namuna Excel: `docs/sample.xlsx` — sintetik (o'ylab topilgan ismlar), mijoz Excel tuzilmasida; `docs/make_sample.py` yasaydi. Haqiqiy mijoz fayli `docs/namuna.xlsx` faqat lokal (.gitignore) — repoga va kodga mijoz xodimlari ismlari kirmasin (repo public).
- Server: `src/Oylik.Server/.env` da (namuna `.env.example`) `OYLIK_REGISTRATION_KEY` va `OYLIK_DB_PASSWORD`, so'ng `docker compose -f src/Oylik.Server/docker-compose.yml up -d --build` → http://localhost:5000 (`/api/health`). Baza — compose ichidagi PostgreSQL (volume `oylik-pgdata`); mavjud tashqi PG uchun `docker-compose.external-pg.yml`; tafsilot `docs/server-postgres.md`. Maxfiy qiymatlar hech qayerga yozilmaydi.
- Server migratsiyasi: `dotnet ef migrations add <Name> -p src/Oylik.Server -s src/Oylik.Server`.
- Desktop↔server sinxronizatsiya mantig'i: `src/Oylik.Data/Sync` (UI'siz; `tests/Oylik.Server.Tests` da testlanadi).
- Mobil: `Oylik.Mobile.sln`; APK: `dotnet publish src/Oylik.Mobile/App/Oylik.Mobile.csproj -c Release -f net10.0-android` → `src/Oylik.Mobile/publish/`. Imzo kaliti `src/Oylik.Mobile/App/signing/` — yo'qotilmasin (yangilanishlar shu kalit bilan).
- Publish: desktop `dotnet publish src/Oylik.Desktop -c Release -r win-x64 -o publish` → bitta `Oylik.exe`; agent `dotnet publish src/Oylik.Agent -c Release -r win-x64 -o publish/agent` → `Oylik.Agent.exe` (tray, Startup'ga qo'yiladi).
- Sinov ma'lumotlari: `OYLIK_HOME=<papka>` muhit o'zgaruvchisi `%LOCALAPPDATA%\Oylik` o'rniga ishlatiladi.
- UI'ni ko'rish: `Oylik.exe --snapshot <papka> [--seed docs/sample.xlsx] [--lang uz-Latn|uz-Cyrl|ru] [--theme light|dark] [--switch-lang ru] [--switch-theme dark]` — har ekranni PNG ga chizadi va chiqadi (`OYLIK_HOME` bilan ishlating).

## Ish taqsimoti (sessiyalar)

- `oy` — nazoratchi: vazifa beradi, natijani tekshiradi. `src/Oylik.Contracts` egasi (DTO o'zgarishi faqat `oy` orqali).
- `oy-exe` (avval `oy-desktop`) — Core davomat qoidalari (A1–A12) + testlar, Data (AttendanceEvent, Device, migratsiya), `src/Oylik.Server` (+Dockerfile), Desktop sinxronizatsiya, Davomat ekrani, QR, A9 maslahat.
- `oy-agent` (4-bosqich) — faqat `src/Oylik.Agent` va `src/Oylik.Data/Agent` (tray «Sozlamalar…»: JOIN + Terminal; terminaldan avtomatik import). `HikTerminalClient`/`PayrollService` o'zgarishi — `oy-exe`dan so'raladi. Reja: `docs/reja-agent-terminal.md`.
- `oy-apk` — faqat `src/Oylik.Mobile` (.NET MAUI Android). Alohida yechim: `Oylik.Mobile.sln` (Contracts + Mobile). `Oylik.sln` ga QO'SHILMAYDI — desktop build/test sekinlashmasin.
- Boshqa sessiyaning papkasidagi fayllarni tahrirlamang; kerak bo'lsa `oy` ga yozing.
- Haqiqiy baza (`%LOCALAPPDATA%\Oylik`) va `demo\data` ga tegmang; sinov uchun `OYLIK_HOME` = scratch papka.
