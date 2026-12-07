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

> **B4 tekshiruvidan keyin (2026-12-07).** Quyidagi tartib tuzatishlarga tayangan: server CLI (`admin …`, texnik xizmat rejimi,
> `merge-installation`), import tekshiruvi bazadan, agentni kursor saqlab qayta ulash. Ular tayyor va mustaqil qayta tekshirilmaguncha
> paket yig'ilmaydi va mijozga o'rnatilmaydi. Server CLI hamma joyda: `docker exec <konteyner> dotnet Oylik.Server.dll admin …`
> (server ishlab turgan konteyner ichida; chiqishda ism yo'q — faqat Id, tabel, sonlar).

## 0. Oldindan (o'tkazish kunidan 1–2 kun oldin)

1. **Holatni o'lchash** (faqat o'qish): `admin list` — o'rnatmalar (Id, nom, xodim/voqea/oy soni, kalit turlari). Xodim soni
   `xodim N (v1 M)`: 0.2.0 dan yangilangan bazada import-legacy'gacha `N` = 0 — xodimlar hali v1 jadvalida (`M`); `xodim 0 (v1 0)`
   bo'lgan o'rnatmada xodim yo'q — u haqiqiy deb tanlansa **to'xtash**. Bittadan ko'p
   o'rnatma bo'lsa — qaysi biri haqiqiy (pul shu yerda), foydalanuvchi tasdiqlaydi; qolganlari §1.5 da birlashtiriladi. Oylik qaysi
   kompyuterda yuritilgan — o'sha kompyuterning `oylik.db` si manba. Shu kompyuterdagi eski Oylik'da Sozlamalar → «Server»
   bo'limidagi **Kompyuter ID** yozib olinadi — u haqiqiy o'rnatma Id'si bilan bir xil bo'lishi kerak (import buni tekshiradi:
   `INSTALLATION_MISMATCH`). Agent va har kompyuter qaysi o'rnatmaga ulangani ham yoziladi.
   **PostgreSQL tasviri:** baza konteynerining aniq versiyasi o'lchanadi — `docker exec <db konteyner> postgres --version` (masalan
   `17.x`) va `docker inspect --format '{{.Config.Image}}' <db konteyner>`. Server `.env` ga `OYLIK_PG_IMAGE=postgres:<o'sha aniq
   versiya>-alpine` yoziladi (major ham, minor ham hozirgisi; `latest` yoki faqat major emas) — compose shu tasvir bilan ishlaydi,
   mashq (§0.2) va tiklash ham AYNAN shu tasvirda qilinadi.
   **Ro'yxat kaliti uzunligi** (qiymati ko'rsatilmaydi): server papkasida
   `((Select-String '^OYLIK_REGISTRATION_KEY=' .env).Line.Length - 23)` — **≥ 32** bo'lishi shart; qisqa bo'lsa 0.3.0 ro'yxatni
   yopadi (mavjud o'rnatmalar ishlayveradi). Almashtirish kerak bo'lsa — yangi tasodifiy kalit (`openssl rand -hex 32`), faqat `.env` ga.
   **`OYLIK_TRUSTED_PROXIES`** — bo'sh qoldiriladi (sukut: `X-Forwarded-For` e'tiborsiz; login/ro'yxat limitlari hamma uchun
   umumiy, hisob qulfi alohida). Docker shlyuzi yoki keng diapazon YOZILMAYDI — LAN'dan published portga kelgan ulanishlar ham
   shlyuzdan ko'rinadi, ya'ni har LAN kompyuter IP'ni soxtalashtira oladi. Faqat proksi compose tarmog'idagi konteyner bo'lsa —
   o'sha konteynerning aniq IP'si.
   **Ma'lum cheklov:** global manzil host'dagi tunnel xizmati orqali kelsa (Docker Desktop), internet va LAN so'rovlari bitta
   shlyuz IP'sidan ko'rinadi — server haqiqiy mijoz IP'sini bilmaydi. Shuning uchun login limiti IP + login juftligi bo'yicha, hisob
   qulfi vaqtinchalik (1, 2, 4… ko'pi bilan 15 daqiqa): bir hisobga hujum boshqalarini to'xtatmaydi, lekin internetdan admin login'iga
   uzluksiz hujum uni vaqtincha qulflab turishi mumkin. Keyingi qadam (alohida kelishuv bilan): global yo'lni alohida published
   portga ajratish yoki tunnelni compose konteyneri qilish — shunda tunnel sarlavhasidagi mijoz IP'siga ishonish mumkin.
2. **Mashq** (mijoz serverida vaqtinchalik konteyner, `docs/server-postgres.md` §5, mijoz bazasi dump'ining NUSXASI bilan, PostgreSQL —
   §0.1 da o'lchangan `OYLIK_PG_IMAGE` tasvirida; asosiy
   server va baza tegilmaydi):
   1. `docker load -i oylik-server-<sana>.tar` → vaqtinchalik konteyner nusxa bazaga → loglarda migratsiyalar, `/api/health`
      `version: 0.3.0`, `protocol: 2`.
   2. Manba `oylik.db` NUSXASIDAN eksport (§1.2) → xulosa fayli. Vosita «eski sxema — avval Oylik.exe ni oching» desa: manba
      kompyuterdagi ESKI `Oylik.exe` bir marta ochiladi (bazani o'zi yangilaydi), keyin qayta nusxa va eksport. 0.3.0 `Oylik.exe` eski
      bazani yangilamaydi.
   3. `admin reset-password` va `admin join-code` (§1.4) → ikki o'rnatma bo'lsa `merge-installation --dry-run` (§1.5) → mashq
      kompyuterida yangi `Oylik.exe` (`OYLIK_HOME` = bo'sh vaqtinchalik papka) → «Mavjud o'rnatmaga ulanish» → `admin` → Sozlamalar →
      «Eski bazadan ko'chirish» (§1.7).
   4. Natija ✓ (bazadan qayta o'qilgan sonlar va har oyning Jami/Avans/Qoldiq fayl bilan aynan mos). `IMPORT_MISMATCH`,
      `INSTALLATION_MISMATCH` yoki farq — o'tkazish qilinmaydi, `oy` ga.
   5. Vaqtinchalik konteyner va nusxa baza o'chiriladi.
3. **Zaxira:** `pg_dump` (compose backup konteyneri) + offsite; tiklash mashqi; eski `Oylik.exe`, `Oylik.Agent.exe`, `agent.json`,
   `agent.db` va `oylik.db` nusxalari saqlanadi.
4. **Mijozga aytiladigan shartlar:** server doim yoqiq (UPS, avtomatik yonish, Docker autostart); server o'chiq bo'lsa Oylik
   ishlamaydi («Server yo'q» ekrani); o'tkazish paytida (~1–2 soat) Oylik ishlatilmaydi; telefon va terminal tanishlari shu paytda
   o'zida saqlanadi va keyin yetib keladi.

## 1. O'tkazish kuni (tartib)

0. **Mustaqil bazaviy qiymat.** ESKI `Oylik.exe` da (oylik yuritilgan kompyuter) har oy uchun (kamida oxirgi 3 yopiq + ochiq oy)
   Oylik ekranidagi **Jami / Avans / Qoldiq** va xodimlar soni yozib olinadi (qog'oz yoki skrinshot — faqat foydalanuvchida). Bu
   eksport faylidan mustaqil tekshiruv (§1.7).
1. **To'xtatish.** Barcha kompyuterlarda Oylik yopiladi. Agent to'xtatiladi: xizmat — `sc stop OylikAgent` (Admin); tray rejimida —
   tray menyusidan chiqish (terminal tanishlari terminalda qoladi, kursor saqlanadi).
2. **Eski baza eksporti** (oylik yuritilgan kompyuterda): `oylik.db` (+`-wal`/`-shm`) `%LOCALAPPDATA%\Oylik\backups\pre-b-<sana>\`
   ga nusxalanadi, eksport shu NUSXADAN:
   ```
   Oylik.LegacyExport.exe "<nusxa>\oylik.db" "<papka>\chiqish.json"
   ```
   → `chiqish.json` va yonida `chiqish.summary.json`. Chiqish kodi 0 — tayyor, 1 — xato (sababi ekranda).
3. **Server yangilanadi:** `docker compose stop oylik-server` (shu paytdan telefonlar o'z navbatida saqlaydi) → `pg_dump` →
   `docker load -i oylik-server-<sana>.tar` → `.env` da `OYLIK_VERSION=<sana>`; compose/`.env` da `Oylik__LegacyDesktopSync` `true`
   qilib qo'yilmagan (sukut `false` — eski exe'lar «Dastur yangilansin» oladi va yoza olmaydi) → `docker compose up -d --no-deps
   oylik-server` → **darhol** `admin maintenance on` (telefon va agent yozuvlari 503 — ular navbatda kutadi; server bayroqni ~5 s
   ichida o'qiydi — keyingi qadamdan oldin 10 s kuting; `off` ham shunday) → `GET /api/health`:
   `status: ok`, `version: 0.3.0`, `protocol: 2`; loglarda migratsiyalar xatosiz. `admin maintenance` (argumentsiz) — «YOQIQ».
   Rejimda o'tadi: o'qish (GET), login/logout, JOIN, ulanish kodi, eski bazadan ko'chirish, kalitlar, hisoblar; qolgan yozuvlar —
   503 (navbatda kutadi). Rejimda yuz yuklamang va terminal buyrug'i bermang (natijasi 503 — buyruq «bajarilmoqda» bo'lib qoladi).
4. **Admin va birinchi kod** (server konsolida; parol va kod faqat ekranda, foydalanuvchiga aytiladi, hech qayerga yozilmaydi):
   ```
   admin reset-password --installation <haqiqiy o'rnatma Id>      → login: admin, yangi parol
   admin join-code      --installation <haqiqiy o'rnatma Id> --kind desktop   → 6 xonali kod (10 daqiqa, bir martalik)
   ```
   Ro'yxat kaliti bu yerda ishlatilmaydi (u faqat yangi o'rnatma yaratadi).
5. **Ikki o'rnatma bo'lsa — birlashtirish** (bitta bo'lsa o'tkazib yuboriladi). `pg_dump` (alohida, shu qadam uchun), so'ng:
   ```
   admin merge-installation --from <A> --to <haqiqiy> [--events-since yyyy-MM-dd] --dry-run
   ```
   Hisobot: har tabel — «ism mos: ha/yo'q», voqealar soni kunlar bo'yicha, yuzlar, qurilmalar; oxirida **iz**. «Yo'q» bo'lsa —
   to'xtash: foydalanuvchi ismlarni desktop ekranida solishtiradi (ism hisobotga ham, chatga ham chiqmaydi); faqat uning qarori bilan
   `--allow-name-mismatch <tabel,…>`. `--events-since` — shu sanadan oldingi A voqealari ko'chirilmaydi (A bilan qoladi). Tasdiqdan
   keyin haqiqiy: o'sha buyruq `--dry-run` siz, `--expect <iz>` bilan (orada yangi voqea kelgan bo'lsa to'xtaydi; texnik rejim
   o'chiq bo'lsa ishlamaydi). Natija: voqealar (DeviceId bilan, yangi Seq), yuzlar, terminal qurilmasi va holati, telefonlar (token
   o'sha — qayta juftlash shart emas; telefon A xodim Id'lari bilan yuborsa server B xodimiga o'giradi) haqiqiy o'rnatmada; A kalitlari
   bekor. A da qoladi: sanadan oldingi va B da takror voqealar. A o'chirilmaydi (§3 dan keyin). B da yo'q tabel to'xtatadi, faqat
   nofaol, voqeasiz va yuzsiz A xodimi o'tkaziladi. Desktoplar ko'chgan voqealarni keyingi yangilashda ko'radi.
6. **Yangi `Oylik.exe`** (birinchi kompyuter — oylik yuritilgan kompyuter): eski exe almashtiriladi (eskisi zaxiraga). Birinchi
   ishga tushirishda **«Serverga ulanish»** ekrani:
   - lokal (Wi-Fi/LAN) va/yoki global manzil → «Tekshirish» (ikkalasi bitta server, protokol 2);
   - **«Mavjud o'rnatmaga ulanish»**: o'rnatma Id + 4-qadamdagi kod → «Ulanish». «Yangi o'rnatma» TANLANMAYDI;
   - eski `oylik.db` topilsa ekranda sariq ogohlantirish; ulangach baza `%LOCALAPPDATA%\Oylik\backups\pre-v2-<sana>\` ga
     ko'chiriladi (o'chirilmaydi);
   - kirish oynasi: `admin` + 4-qadamdagi parol.
7. **Eski ma'lumotni ko'chirish** (shu kompyuterda, `admin`): Sozlamalar → «Eski bazadan ko'chirish» → `chiqish.json` → tasdiq
   (standart «Yo'q»). Server import'dan keyin **bazadan qayta o'qiydi** va fayl bilan solishtiradi; farq, boshqa o'rnatmaga tegishli
   yoki manbasi yo'qolgan voqea bo'lsa import bekor qilinadi (`IMPORT_MISMATCH`, ro'yxat bilan) — **to'xtash**, `oy` ga (odatda §1.5
   bajarilmagan). `INSTALLATION_MISMATCH` — fayl boshqa o'rnatmadan: **to'xtash** (noto'g'ri o'rnatma yoki noto'g'ri fayl). Yashil ✓
   dan keyin Oylik ekranidagi har oy **§1.0 da yozib olingan** Jami/Avans/Qoldiq bilan solishtiriladi — farq bo'lsa to'xtash.
8. **Hisoblar:** Sozlamalar → Hisoblar: buxgalter (Buxgalter), rahbar (Rahbar), kerak bo'lsa qorovul (parol ≥ 8 belgi); `admin`
   paroli almashtiriladi (o'z paroli — joriy parol so'raladi). Ketma-ket 5 noto'g'ri parol hisobni vaqtincha qulflaydi (1, 2, 4, 8,
   ko'pi bilan 15 daqiqa; ekranda qolgan daqiqa) — kutish yoki Admin parol o'rnatadi / server konsolida `admin reset-password`.
   Server yangilangach oldin ochilgan sessiyalar yaroqsiz: har desktop bir marta qayta kirishni so'raydi (xato emas).
9. **Boshqa desktoplar:** birinchi kompyuterda Sozlamalar → «Ulanish kodi» → turi **Kompyuter** → har kompyuterda yangi `Oylik.exe`
   → «Mavjud o'rnatmaga ulanish» → o'z hisobi bilan kirish (masalan asosiy PC — Rahbar yoki ko'rish roli). Hamma kompyuterda bir xil
   versiya. Eski kalitlarni alohida bekor qilish shart emas: §1.5 `merge-installation` A ning HAMMA kalitlari va sessiyalarini o'zi
   bekor qiladi (asosiy PC'ning eski A desktop kaliti ham). Tekshiruv: `admin list` — A qatorida `kalitlar: desktop 0, agent 0,
   bekor qilingan N`. Ko'rinmasa — to'xtash, `oy` ga. (Bitta kalitni bekor qilish — o'g'irlangan/almashtirilgan PC — UI keyingi relizda.)
10. **Agent:** yangi `Oylik.Agent.exe` eskisining o'rniga; `agent.json` (terminallar: eshik nomi, manzil, rejim) tekshiriladi.
    - Agent haqiqiy o'rnatmada bo'lsa — qayta ulash shart emas, `sc start OylikAgent` (yoki tray).
    - Boshqa o'rnatmada bo'lsa (§1.5 dagi A): birinchi kompyuterda Sozlamalar → «Ulanish kodi» → turi **Agent** → agent tray
      «Sozlamalar…» → «Ulanish» kod bilan → agent **tabel ↔ ism tekshiruvi** natijasini ko'rsatadi (mos kelmaganlar bo'lsa —
      to'xtash, foydalanuvchi qarori) → tasdiq. Kursor saqlanadi: eski tanishlar qayta yuborilmaydi, to'xtash paytidagilari keladi;
      yuzlar qayta tekshiriladi. Kod tekshiruvdan oldin ishlatiladi: «Yo'q» bosilsa yoki to'xtatilsa — serverda ishlatilmagan agent
      kaliti qoladi (hech kimda emas, `admin list` da `agent` soniga qo'shiladi; bekor qilish UI'si keyingi relizda), qayta urinish —
      yangi kod bilan.
    Tekshiruv: tray «ulandi», desktopda terminallar holati.
11. **Texnik xizmat tugadi:** `admin maintenance off` → telefon va agent navbatidagi tanishlar yetib keladi. Terminalda tanish →
    desktoplarda 2–10 s ichida; o'tkazish paytidagi tanishlar Davomat'da manba (eshik) nomi bilan.
12. **Telefon (APK):** o'zgarmaydi; xodimlar ro'yxati yangilanganini tekshirish. Yangi telefon — Sozlamalar → «Telefonlar» →
    «QR ko'rsatish».
13. **Yakun:** `GET /api/v2/admin/summary` (desktop Sozlamalaridagi ko'rsatkich): xodim/voqea/oy soni, oxirgi zaxira, terminallar;
    `pg_dump` (o'tkazishdan keyin).

## 2. Qaytarish

- **Har qaytarishdan oldin yangi bazadan ham `pg_dump`** — o'tkazishdan keyin kelgan telefon/terminal voqealari va yozuvlar shu
  dump'da qoladi (telefon ularni «yetkazildi» deb hisoblaydi, qayta yubormaydi); kerak bo'lsa ular qo'lda qaytariladi.
- 7-qadamgacha: server 3-qadamdagi dump'dan, eski tasvir tegi (`OYLIK_VERSION`), eski `Oylik.exe` —
  `backups\pre-v2-<sana>\oylik.db` (+`-wal`/`-shm`) `%LOCALAPPDATA%\Oylik\` ga qaytariladi, `server.json` olib tashlanadi.
- 5-qadam (merge) dan keyin: 5-qadam oldidagi dump'dan.
- 7-qadamdan keyin (yangi desktopda yozuvlar bo'lgan): serverni qaytarish = o'sha yozuvlar yo'qoladi — faqat foydalanuvchi qarori
  bilan.
- Agent: eski `Oylik.Agent.exe`, `agent.json`, `agent.db` zaxiradan — uchalasi birga (eski exe yangi `agent.json` maydonlarini, masalan
  `initialLookBackDays`, rad etadi).
- Texnik rejim paytida olingan dump'dan tiklansa, bayroq yoqiq holda tiklanadi → `admin maintenance off`.

## 3. Qabul ro'yxati

- [ ] `/api/health`: `version: 0.3.0`, `protocol: 2`; texnik xizmat rejimi o'chiq.
- [ ] `import-legacy` ✓ (bazadan qayta o'qilgan, fayl bilan aynan mos) va har oy §1.0 dagi qo'lda yozilgan qiymatlar bilan bir xil.
- [ ] Yopiq oylar o'zgarmagan; R8 qarz keyingi oyda.
- [ ] Ikki o'rnatma bo'lgan bo'lsa: ko'chgan voqealar manba (eshik) nomi bilan, «qo'lda» emas; yuzlar soni kutilgandek; A ning
      hamma kalitlari bekor (eski A exe/agent yoza olmaydi).
- [ ] Eski `Oylik.exe` serverga yoza olmaydi («Dastur yangilansin»).
- [ ] Ikki kompyuterda bitta o'rnatma: birida yozilgani ikkinchisida 2 s ichida; bir katakni ikkalasi tahrirlasa — ziddiyat
      xabari (qayta yuklash), jim yo'qolish yo'q.
- [ ] Davomat oyi, Bugun paneli, «Tasdiqlash kerak» — eski bilan bir xil; manba nomlari (eshik) ko'rinadi.
- [ ] Hisob varaqasi va vedomost PDF: 3 tilda ochiladi, saqlanadi (`.pdf`), chop etiladi.
- [ ] Rollar: Buxgalter — oylik; Rahbar — faqat ko'rish; Qorovul — faqat davomat.
- [ ] Server o'chirilsa desktopda «Server yo'q», qayta yonsa o'zi ulanadi va sahifa yangilanadi (forma yo'qolmaydi).
- [ ] Agent: terminal voqeasi desktopda; agent qayta ishga tushsa yoki qayta ulansa voqealar takrorlanmaydi.
- [ ] Telefon tokeni v2 ga 403; telefon davomati ishlaydi; texnik xizmat paytidagi telefon voqealari yetib kelgan.
- [ ] Zaxira konteyneri yangi bazani ham oladi; tiklash mashqi o'tgan.
- [ ] Birlashtirilgan A o'rnatmasi bir hafta barqaror ishlagandan keyin, foydalanuvchi qarori bilan o'chiriladi.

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
