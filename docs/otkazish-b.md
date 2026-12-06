# O'tkazish yo'riqnomasi — lokal `oylik.db` dan server-markaziy Oylik'ga (Bosqich 7, B4)

Mijoz nomi/IP/parol bu hujjatga yozilmaydi (misollar `192.0.2.x`, `example`). Bajaruvchi: mijoz tomonidagi sessiya; `oy` — tekshiruv.

## 0. Oldindan (o'tkazish kunidan 1–2 kun oldin)

1. **Holatni o'lchash** (SQL, faqat o'qish): `Installations` (soni, nomlari, `JoinCount`), har birida `Employees`/`Events` soni,
   `ApiKeys` turlari. Bittadan ko'p o'rnatma bo'lsa — qaysi biri haqiqiy, foydalanuvchi tasdiqlaydi. Desktop bazasi qaysi
   kompyuterda (oylik yuritilgan) — o'sha `oylik.db` manba.
2. **Mashq** (mijoz serverida vaqtinchalik konteyner, `docs/server-postgres.md` §5): yangi `oylik-server:<teg>` tasviri + mijoz
   dump'i nusxasi → migratsiyalar (Events timestamptz, PayrollTables, EventsNote, Terminals) → `admin/bootstrap` → `import-legacy`
   manba `oylik.db` NUSXASIDAN → javobdagi qator sonlari va oy yig'indilari `Oylik.LegacyExport.exe` xulosasi bilan bir xil.
   Farq bo'lsa — o'tkazish qilinmaydi, `oy` ga.
3. Zaxira: `pg_dump` (compose backup konteyneri) + offsite; tiklash mashqi; eski `Oylik.exe` va `oylik.db` nusxalari saqlanadi.
4. Mijozga aytiladigan shartlar: server doim yoqiq (UPS, avtomatik yonish, Docker autostart); server o'chiq bo'lsa Oylik ishlamaydi;
   o'tkazish paytida (~1 soat) Oylik ishlatilmaydi.

## 1. O'tkazish kuni (tartib)

1. Barcha kompyuterlarda Oylik yopiladi; agent to'xtatiladi (xizmat: `sc stop OylikAgent`).
2. `pg_dump` (yangi), `oylik.db` (+`-wal`/`-shm`) nusxasi `backups\pre-b-<sana>\` ga.
3. Server yangilanadi: `.env` `OYLIK_VERSION=<teg>` → `docker compose -p oylik up -d --no-deps oylik-server` → `/api/health`
   `protocol: 2`, loglarda migratsiyalar.
4. Admin hisobi: `POST /api/v2/admin/bootstrap {registrationKey, installationId}` → `admin` + bir martalik parol (faqat foydalanuvchiga).
5. Eski baza eksporti (oylik yuritilgan kompyuterda, 2-qadamdagi NUSXADAN): `Oylik.LegacyExport.exe <oylik.db> <chiqish.json>`
   (o'tkazish paketidagi alohida vosita; `dotnet publish tools/Oylik.LegacyExport -c Release -r win-x64 -o <papka>` → bitta exe)
   → `chiqish.json` va yonida `chiqish.summary.json` (jadval sonlari, oy yig'indilari). Chiqish kodi 0 — tayyor, 1 — xato (xabar ekranda).
   B2.7 versiyadagi `Oylik.exe --export-legacy <oylik.db> <chiqish.json>` ham xuddi shu natijani beradi; B2.8 dan Oylik.exe da yo'q.
6. Import: `POST /api/v2/admin/import-legacy` (Admin sessiyasi) ← `chiqish.json` → javob: jadval sonlari, oy yig'indilari,
   ogohlantirishlar (seed almashganlar). 5-qadam xulosasi bilan taqqoslanadi — mos bo'lmasa to'xtash (`oy` ga), server
   dump'dan qaytariladi.
7. Desktoplar: yangi `Oylik.exe` (hamma kompyuterda bir xil versiya). Birinchi ishga tushirish: server manzillari (6.1) →
   o'rnatma kaliti (mavjud `server.json` yoki JOIN kodi) → kirish oynasi (`admin` + parol) → Oylik ekranida oylar/qatorlar ko'rinadi,
   Jami/Qoldiq eski bilan bir xil (3 oy tekshiriladi). Eski `oylik.db` endi o'qilmaydi (zaxirada qoladi).
8. Hisoblar: Admin → Sozlamalar → Hisoblar: buxgalter (Buxgalter), rahbar (Rahbar), kerak bo'lsa qorovul; admin paroli almashtiriladi.
9. Agent: `agent.json` (terminallar: eshik nomi, manzil, rejim) tekshiriladi; xizmat ishga tushadi (`sc start OylikAgent`); tray;
   logda «ulandi», terminallar holati desktopda; terminalda tanish → ikkala desktopda 2–10 s da; 30 kunlik import — «N kun» sozlamasi
   (odatda 0 — eski voqealar serverda bor).
10. Telefon (APK): o'zgarmaydi (v1); xodimlar ro'yxati yangilanganini tekshirish.
11. Yakun: `GET /api/v2/admin/summary` — xodim/voqea/oy soni, oxirgi zaxira, terminallar; `pg_dump` (o'tkazishdan keyin).

## 2. Qaytarish

- 6-qadamgacha: server dump'dan (`pre-b`), eski tasvir tegi, eski `Oylik.exe` — hech narsa yo'qolmagan (eski baza o'qilmagan).
- 7-qadamdan keyin (yangi desktopda yozuvlar bo'lgan): serverni qaytarish = o'sha yozuvlar yo'qoladi — faqat foydalanuvchi qarori
  bilan; avval yangi `pg_dump`.
- Agent: eski `agent.db`/`agent.json` zaxirada; xizmat o'chiriladi (`--uninstall-service`), eski exe.

## 3. Tekshiruv ro'yxati (qabul)

- [ ] Ikki kompyuterda bitta hisob — bir xil oy/katak; birida yozilgani ikkinchisida 2 s ichida.
- [ ] Yopiq oylar o'zgarmagan (3 oyning Jami/Avans/Qoldiq eski bilan bir xil); R8 qarz keyingi oyda.
- [ ] Davomat oyi, Bugun paneli, Tasdiqlash kerak — eski bilan bir xil; manba nomlari (eshik) ko'rinadi.
- [ ] Server o'chirilsa desktopda «Server yo'q», qayta yonsa o'zi ulanadi.
- [ ] Telefon tokeni v2 ga 403; eski desktop (v1) 426.
- [ ] Zaxira konteyneri yangi bazani ham oladi; tiklash mashqi o'tgan.
