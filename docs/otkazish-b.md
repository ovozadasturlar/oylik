# O'tkazish yo'riqnomasi — lokal `oylik.db` dan server-markaziy Oylik'ga (B4, versiya 0.3.0)

Mijoz nomi, IP, parol va kalitlar bu hujjatga yozilmaydi (misollar `192.0.2.x`, `example`). Bajaruvchi — mijoz tomonidagi sessiya;
`oy` — tekshiruv. Maxfiy qiymatlar (ro'yxat kaliti, admin paroli) faqat ekranda/foydalanuvchida — buyruq tarixiga, faylga, chatga
yozilmaydi (pastdagi buyruqlar ularni `Read-Host` bilan so'raydi).

**Nima o'zgaradi:** desktop endi faqat server bilan ishlaydi (lokal baza yo'q). Yangi `Oylik.exe` (0.3.0) eski `oylik.db`ni
o'qimaydi — eski ma'lumot serverga **bir marta** `import-legacy` bilan ko'chiriladi. Agent (`Oylik.Agent.exe`) va telefon (APK)
o'z kalitlari bilan ishlashda davom etadi.

**Paket** (`oy` yig'adi, §4 buyruqlari bilan; `SHA256SUMS.txt` bilan tekshiriladi):

| Fayl | Qayerga |
|---|---|
| `oylik-server-<sana>.tar` (`docker save`) | server (Docker) |
| `Oylik.exe` | har desktop kompyuter |
| `Oylik.Agent.exe` | agent kompyuteri (terminallar tarmog'ida) |
| `Oylik.LegacyExport.exe` | eski `oylik.db` turgan kompyuter (bir marta) |
| APK | o'zgarmaydi |

## 0. Oldindan (o'tkazish kunidan 1–2 kun oldin)

1. **Holatni o'lchash** (SQL, faqat o'qish): `Installations` (soni, nomlari, `JoinCount`), har birida `Employees`/`Events` soni,
   `ApiKeys` turlari. Bittadan ko'p o'rnatma bo'lsa — qaysi biri haqiqiy, foydalanuvchi tasdiqlaydi. Oylik qaysi kompyuterda
   yuritilgan — o'sha kompyuterning `oylik.db` si manba. Shu kompyuterdagi eski Oylik'da Sozlamalar → «Server» bo'limidagi
   **Kompyuter ID** (o'rnatma Id) yozib olinadi — u `Installations` dagi haqiqiy o'rnatma bilan bir xil bo'lishi kerak.
2. **Mashq** (mijoz serverida vaqtinchalik konteyner, `docs/server-postgres.md` §5, mijoz bazasi dump'ining NUSXASI bilan; asosiy
   server va baza tegilmaydi):
   1. `docker load -i oylik-server-<sana>.tar` → vaqtinchalik konteyner nusxa bazaga → loglarda migratsiyalar, `/api/health`
      `version: 0.3.0`, `protocol: 2`.
   2. Manba `oylik.db` NUSXASIDAN eksport (§1.2) → xulosa fayli.
   3. bootstrap (§1.4) → mashq kompyuterida yangi `Oylik.exe` (`OYLIK_HOME` = bo'sh vaqtinchalik papka) → setup «Mavjud
      o'rnatmaga ulanish» (§1.5–1.6) → kirish `admin` → Sozlamalar → «Eski bazadan ko'chirish» (§1.7).
   4. Natija xulosa fayli bilan **aynan** mos (jadval sonlari, har oyning Jami/Avans/Qoldiq). Farq bo'lsa — o'tkazish qilinmaydi,
      `oy` ga.
   5. Vaqtinchalik konteyner va nusxa baza o'chiriladi.
3. **Zaxira:** `pg_dump` (compose backup konteyneri) + offsite; tiklash mashqi; eski `Oylik.exe`, `Oylik.Agent.exe`, `agent.json`,
   `agent.db` va `oylik.db` nusxalari saqlanadi.
4. **Mijozga aytiladigan shartlar:** server doim yoqiq (UPS, avtomatik yonish, Docker autostart); server o'chiq bo'lsa Oylik
   ishlamaydi («Server yo'q» ekrani); o'tkazish paytida (~1 soat) Oylik ishlatilmaydi.

## 1. O'tkazish kuni (tartib)

1. **To'xtatish.** Barcha kompyuterlarda Oylik yopiladi. Agent to'xtatiladi: xizmat — `sc stop OylikAgent` (Admin); tray rejimida —
   tray menyusidan chiqish.
2. **Eski baza eksporti** (oylik yuritilgan kompyuterda): `oylik.db` (+`-wal`/`-shm`) `%LOCALAPPDATA%\Oylik\backups\pre-b-<sana>\`
   ga nusxalanadi, eksport shu NUSXADAN:
   ```
   Oylik.LegacyExport.exe "<nusxa>\oylik.db" "<papka>\chiqish.json"
   ```
   → `chiqish.json` va yonida `chiqish.summary.json` (jadval sonlari, oy yig'indilari). Chiqish kodi 0 — tayyor, 1 — xato (sababi
   ekranda). `Oylik.exe` ning o'zida eksport yo'q (0.3.0 da `--export-legacy` shu vositaga yo'naltiradi).
3. **Server yangilanadi:** `pg_dump` (yangi) → `docker load -i oylik-server-<sana>.tar` → `.env` da `OYLIK_VERSION=<sana>` →
   `docker compose up -d --no-deps oylik-server` (mavjud compose bilan — `docs/server-postgres.md` «Mavjud o'rnatmani yangilash»)
   → `GET /api/health`: `status: ok`, `version: 0.3.0`, `protocol: 2`; loglarda migratsiyalar xatosiz.
4. **Admin hisobi** (kalitsiz; ro'yxat kaliti — server `.env` dagi `OYLIK_REGISTRATION_KEY`, ekranda so'raladi). Istalgan
   kompyuterda PowerShell:
   ```powershell
   $base = 'http://<server>:5000'          # yoki global manzil
   $id   = '<Kompyuter ID>'                # 0.1-qadamdagi o'rnatma Id
   $sec  = Read-Host 'Ro''yxat kaliti' -AsSecureString
   $key  = [Net.NetworkCredential]::new('', $sec).Password
   Invoke-RestMethod -Method Post "$base/api/v2/admin/bootstrap" -ContentType 'application/json' `
     -Body (@{ registrationKey = $key; installationId = $id } | ConvertTo-Json)
   Remove-Variable key, sec
   ```
   → `login: admin`, `password: …` (bir martalik; faqat foydalanuvchiga beriladi, hech qayerga yozilmaydi). Qayta chaqirilsa parol
   almashadi va admin sessiyalari yopiladi.
5. **Ulanish kodi** — HALI ESKI `Oylik.exe` turgan kompyuterda: Sozlamalar → «Boshqa zavod» → «Ulanish kodi yaratish» → 6 xonali
   kod (10 daqiqa, bir martalik). Kompyuter ID shu oynaning «Server» bo'limida. Kod har yangi kompyuter uchun alohida.
6. **Yangi `Oylik.exe`** (birinchi kompyuter — oylik yuritilgan kompyuter): eski exe almashtiriladi (eskisi zaxiraga). Birinchi
   ishga tushirishda **«Serverga ulanish»** ekrani:
   - lokal (Wi-Fi/LAN) va/yoki global manzil → «Tekshirish» (ikkalasi bitta server, protokol 2);
   - **«Mavjud o'rnatmaga ulanish»**: Kompyuter ID + 5-qadamdagi kod → «Ulanish». «Yangi o'rnatma» TANLANMAYDI (u bo'sh yangi
     o'rnatma yaratadi — ekran ogohlantiradi va tasdiq so'raydi);
   - eski `oylik.db` topilsa ekranda sariq ogohlantirish; ulangach baza `%LOCALAPPDATA%\Oylik\backups\pre-v2-<sana>\` ga
     ko'chiriladi (o'chirilmaydi);
   - kirish oynasi: `admin` + 4-qadamdagi parol.
7. **Eski ma'lumotni ko'chirish** (shu kompyuterda, `admin`): Sozlamalar → «Eski bazadan ko'chirish» → «Eksport faylini tanlash…» →
   `chiqish.json` → tasdiq (standart «Yo'q») → natija: jadval sonlari va har oyning Jami/Avans/Qoldiq; yonidagi
   `chiqish.summary.json` bilan avtomatik taqqoslanadi — yashil «✓ … aynan mos» bo'lishi shart. Sariq «✗ … FARQ» (qaysi jadval/oy)
   yoki «Xulosa fayli … topilmadi» — **to'xtash** (`oy` ga), server 3-qadamdagi dump'dan qaytariladi. Bir martalik: bo'sh bo'lmagan o'rnatmaga server rad etadi.
   Keyin Oylik ekranida 3 oy tekshiriladi (Jami/Avans/Qoldiq eski bilan bir xil).
8. **Hisoblar:** Sozlamalar → Hisoblar: buxgalter (Buxgalter), rahbar (Rahbar), kerak bo'lsa qorovul; `admin` paroli
   almashtiriladi.
9. **Boshqa desktoplar:** birinchi (yangi) kompyuterda Sozlamalar → «Ulanish kodi» → «Ulanish kodi yaratish» (Kompyuter ID, kod,
   «Nusxalash») → har kompyuterda yangi `Oylik.exe` → setup «Mavjud o'rnatmaga ulanish» → o'z hisobi bilan kirish. Hamma
   kompyuterda bir xil versiya.
10. **Agent:** yangi `Oylik.Agent.exe` eskisining o'rniga (kalit `agent.db`da — qayta ulanish shart emas); `agent.json`
    (terminallar: eshik nomi, manzil, rejim) tekshiriladi; `sc start OylikAgent` (yoki tray). Tekshiruv: tray «ulandi», desktopda
    terminallar holati; terminalda tanish → desktoplarda 2–10 s ichida. 30 kunlik import — «N kun» (odatda 0: eski voqealar
    serverga ko'chgan).
11. **Telefon (APK):** o'zgarmaydi; xodimlar ro'yxati yangilanganini tekshirish. Yangi telefon — Sozlamalar → «Telefonlar» →
    «QR ko'rsatish».
12. **Yakun:** `GET /api/v2/admin/summary` (admin sessiyasi — desktop Sozlamalaridagi ko'rsatkich bilan bir xil): xodim/voqea/oy
    soni, oxirgi zaxira, terminallar; `pg_dump` (o'tkazishdan keyin).

## 2. Qaytarish

- 7-qadamgacha: server 3-qadamdagi dump'dan, eski tasvir tegi (`OYLIK_VERSION`), eski `Oylik.exe` —
  `backups\pre-v2-<sana>\oylik.db` (+`-wal`/`-shm`) `%LOCALAPPDATA%\Oylik\` ga qaytariladi, `server.json` olib tashlanadi. Hech narsa
  yo'qolmaydi (eski baza o'qilmagan).
- 7-qadamdan keyin (yangi desktopda yozuvlar bo'lgan): serverni qaytarish = o'sha yozuvlar yo'qoladi — faqat foydalanuvchi qarori
  bilan; avval yangi `pg_dump`.
- Agent: eski `Oylik.Agent.exe`, `agent.json`, `agent.db` zaxiradan.

## 3. Qabul ro'yxati

- [ ] `/api/health`: `version: 0.3.0`, `protocol: 2`.
- [ ] `import-legacy` natijasi `chiqish.summary.json` bilan aynan mos (jadval sonlari, har oy).
- [ ] Yopiq oylar o'zgarmagan (3 oyning Jami/Avans/Qoldiq eski bilan bir xil); R8 qarz keyingi oyda.
- [ ] Ikki kompyuterda bitta o'rnatma: birida yozilgani ikkinchisida 2 s ichida; bir katakni ikkalasi tahrirlasa — ziddiyat
      xabari (qayta yuklash), jim yo'qolish yo'q.
- [ ] Davomat oyi, Bugun paneli, «Tasdiqlash kerak» — eski bilan bir xil; manba nomlari (eshik) ko'rinadi.
- [ ] Hisob varaqasi va vedomost PDF: 3 tilda ochiladi, saqlanadi (`.pdf`), chop etiladi.
- [ ] Rollar: Buxgalter — oylik; Rahbar — faqat ko'rish; Qorovul — faqat davomat.
- [ ] Server o'chirilsa desktopda «Server yo'q», qayta yonsa o'zi ulanadi (forma yo'qolmaydi).
- [ ] Agent: terminal voqeasi desktopda; agent qayta ishga tushsa voqealar takrorlanmaydi.
- [ ] Telefon tokeni v2 ga 403; telefon davomati ishlaydi.
- [ ] Zaxira konteyneri yangi bazani ham oladi; tiklash mashqi o'tgan.

## 4. Chiqarish buyruqlari (paketni `oy` yig'adi)

Repo ildizida, toza ishchi daraxtdan (`git status` bo'sh), teg qo'yilgan commit'dan. **Hech narsa `publish/` ga yozilmaydi** —
`<chiqish>` = alohida papka (masalan `%TEMP%\oylik-release-<sana>`). Versiya — `Directory.Build.props` (`<Version>`), hamma
loyihada bitta.

```powershell
$out  = "$env:TEMP\oylik-release-<sana>"   # repo ichida emas
$date = '<sana>'                             # masalan 20261207

# 0. Tekshiruv: build 0/0 va to'liq suite (Core, Client, Server [+PG], Desktop) yashil
dotnet build Oylik.sln -c Release

# 1. Server tasviri (build konteksti — repo ildizi; Dockerfile Server'ning hamma loyiha bog'lanishlarini ko'chiradi —
#    ArchitectureTests.Server_docker_image_copies_every_project_the_server_builds_from)
docker build -f src/Oylik.Server/Dockerfile -t "oylik-server:$date" .
docker save -o "$out\oylik-server-$date.tar" "oylik-server:$date"

# 2. Desktop — bitta Oylik.exe (QuestPDF Lato fayli publish'ga kirmaydi; pdb'lar paketga qo'shilmaydi)
dotnet publish src/Oylik.Desktop -c Release -r win-x64 -o "$out\desktop"
Copy-Item "$out\desktop\Oylik.exe" $out

# 3. Agent — bitta Oylik.Agent.exe
dotnet publish src/Oylik.Agent -c Release -r win-x64 -o "$out\agent"
Copy-Item "$out\agent\Oylik.Agent.exe" $out

# 4. Eski baza eksport vositasi — bitta Oylik.LegacyExport.exe
dotnet publish tools/Oylik.LegacyExport -c Release -r win-x64 -o "$out\legacy-export"
Copy-Item "$out\legacy-export\Oylik.LegacyExport.exe" $out

# 5. Nazorat yig'indilari (paketdagi fayllar)
Get-ChildItem $out -File | Get-FileHash -Algorithm SHA256 |
  ForEach-Object { "{0}  {1}" -f $_.Hash.ToLower(), $_.Path.Split('\')[-1] } |
  Set-Content "$out\SHA256SUMS.txt" -Encoding ascii
```

Paketdan oldin tekshiriladi:
- `docker run --rm` bilan emas — mashq konteynerida (§0.2) `/api/health` → `version: 0.3.0`.
- `Oylik.exe` alohida papkada YOLG'IZ (yonida boshqa fayl yo'q) ishga tushadi; `OYLIK_HOME` = bo'sh papka → «Serverga ulanish»
  ekrani; DemoServer snapshot (`dotnet run --project tools/Oylik.DemoServer -- --seed docs/sample.xlsx --now
  2026-10-13T10:30+05:00 --snapshot <papka> --exe <paket>\Oylik.exe`) → ekranlar va `V2-Pdf-*.pdf`.
- `Oylik.Agent.exe` ichida eski stek yo'q (ArchitectureTests: Agent/Desktop/Server/Client ↛ `Oylik.Legacy`).
- APK — o'zgarmaydi (paketga eski fayl o'zi; yangi imzo shart emas).
