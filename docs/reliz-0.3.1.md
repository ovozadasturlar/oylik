# Reliz 0.3.1 (B4) — xususiyat → commit

0.3.0 ga nisbatan mustaqil tekshiruv (B4, 2026-12-07) tuzatishlari. Har band — commit va testlari; batafsil shartnoma
`docs/api-v2.md` §10, o'tkazish tartibi `docs/otkazish-b.md`.

## Xavfsizlik va kirish

| Xususiyat | Commit | Hujjat |
|---|---|---|
| Server ICU bilan, ism solishtirish kulturasiz holatda ham ishlaydi | 8caa680 | — |
| Eski (v1) desktop sinxroni sukut bo'yicha yopiq (`LegacyDesktopSync=false`) | 2501360 | api-v2 §10 |
| Desktop kaliti boshqaruv yo'llarida v2 sessiya + rol; join turi kod yaratuvchidan | 4af9111, a3d08ab | api-v2 §10 |
| Tiklash faqat operator CLI (`admin list/reset-password/join-code`) | 9ebecf9, 86100cf | runbook §1.4 |
| Ro'yxat kaliti ≥ 32 belgi, ro'yxat yo'llari limiti | 7276bf6, ff478c6 | runbook §0.1 |
| `X-Forwarded-For` faqat `OYLIK_TRUSTED_PROXIES` dan | c6c04b3, 1578ffc, 5c5b191 | runbook §0.1 |
| Tana limitlari: global 2 MB, yo'l bo'yicha limitlar, import-legacy tanasi Admin'dan keyin | 3cb794a, 737e540 | api-v2 §10 |
| Mashina kalitini bekor qilish (API) | 17fcce7 | api-v2 §10 |
| «Kompyuterlar» ro'yxati va «Bekor qilish» (desktop) | 92d7627 | — |
| Parol ≥ 8, hisob qulfi 1/2/4/8/≤15 daq, login limiti IP+login, PBKDF2 600k, joriy parol, sessiya 7 kun va kalitga bog'liq | 88f2e72, 2ccefb9 | api-v2 §10, runbook §8 |
| Hisob qulfi parallel urinishlarda ham ishlaydi (urinish Verify'dan oldin band qilinadi, yakunlanmagani 2 daqiqada eskiradi) | c3018a1 | — |
| Telefon faqat o'zi yozgan voqeani bekor qiladi; telefon yozuvlari auditda | 2c153ef | — |
| Telefon juftlash va JOIN limiti o'rnatma bo'yicha, kod tekshiruvidan oldin atomik (parallel so'rovlar ham ≤ 5); bir vaqtda ≤ 16 so'rov, DB hovuzi ≤ 50 | 047c78e, 37c819a | server-postgres §2.2 |

## Ma'lumot to'g'riligi

| Xususiyat | Commit | Hujjat |
|---|---|---|
| Voqeadan keyin ochiq oy jadvalli qatorlari qayta hisoblanadi (eskirgan jami yo'q) | 5b23c3c | api-v2 §10 |
| Qayta hisob faqat voqeasi kelgan xodimlarning jadvalli qatorlari (ko'p telefon yukida tez), xatosi logga — javob 200 | 1bb7811 | api-v2 §10 |
| Kun istisnosida tanaffus (null — shablon, 0 — tanaffussiz) | 43a186f | api-v2 §10 |
| Oy qatorini olib tashlash — pul/davomat bo'lsa 409 `LINE_NOT_EMPTY`; qator qo'shish | 47829bf | api-v2 §10 |
| Excel import xodim kartasini o'zgartirmaydi; tabel bo'yicha moslash | fc02600, 13075a1 | api-v2 §10 |
| Chegaralar commit'dan oldin (pul, koeffitsient, kun, avans sanasi oy ichida) | 28a549d | api-v2 §10 |
| Idempotentlik: avans, qo'lda voqea, Excel import (`ID_CONFLICT`, 30 kun) | e84375c, 3e3f212, c4900e9 | api-v2 §10 |
| Davomat faqat so'ralgan oylar oynasida (#10) | 4bf8f30 | — |
| import-legacy: bazadan qayta o'qib tekshirish, `INSTALLATION_MISMATCH`, `IMPORT_MISMATCH`, terminal manbasi, tombstone, audit; exporter bitta snapshot | 28e170a, b301c83 | api-v2 §10, runbook §1.7 |

## O'tkazish va ishlatish

| Xususiyat | Commit | Hujjat |
|---|---|---|
| Texnik xizmat rejimi (`admin maintenance on/off`, 503 `MAINTENANCE`) | 05a0681, 25ac0f2, 18758e9 | api-v2 §10, runbook §1.3 |
| Ikki o'rnatmani birlashtirish (`admin merge-installation`, dry-run, iz, taxalluslar) | a4196fb, 8d0ce93, 4751e77 | runbook §1.5, §1.9 |
| Birlashtirish: bir xil xodim Id'si — taxallussiz; B da bekor qilingan tap A dan qaytmaydi; «Yaqin takror», «turi boshqa» hisoboti | 25e1c54, 297a46a | runbook §1.5 |
| `admin list` — `xodim N (v1 M)` (yangilangan bazada import'gacha) | 607af48 | runbook §0.1 |
| `admin period-diff` — eksport fayli ↔ server oy qatorlari (ismsiz, kod 3 — to'xtash), Jadval farqi voqealar bilan tushuntiriladi, yopiq oy aynan, yaqin takror | c7046a7, 24e3d0d | runbook §1.7 |
| Yo'riqnoma: haqiqiy fayl bilan mashq, agent fayllari to'rttalasi, qaytarishda telefon navbati, R2 qoidalari | 4b7dfc6, a2a0268 | runbook §0–§2 |
| Agent: boshqa o'rnatmaga o'tish kursorni saqlaydi; tabel↔ism tekshiruvi; 503 + Retry-After | 1c845c1, 919c015 | runbook §1.10 |
| Docker: aniq teglar, root'siz, healthcheck; PostgreSQL sukuti 17.12 (`OYLIK_PG_IMAGE`) | c609b4d, aa66b01, a902760 | server-postgres §1, §7 |
| Desktop: qayta ulanganda ochiq bo'limlar qayta o'qiladi, saqlanmagan kiritish qoladi | a67b101 | — |
| Desktop: server IP o'zgarsa LAN'dan server ID bo'yicha topiladi; «Server yo'q» oynasida manzilni o'zgartirish | d9cb7f7 | — |

## Ma'lum cheklovlar (keyingi relizda)

- Autentifikatsiyali yo'llarda tana auth'dan oldin bog'lanadi (anonim buzuq JSON → 500) — N2.
- Bir vaqtda tahrir (xmin 409) xabari — N4.
- Global manzil `https` majburiyligi — #13.
- Sozlamalarda server manzilini tahrirlash (hozir — «Server yo'q» oynasida).
- JOIN'dan keyin ochiq «Kompyuterlar» ro'yxati keyingi qayta o'qishda yangilanadi.
- O'chirilgan avans/voqea eski takror so'rov bilan qayta yaratiladi (tombstone yo'q).
- Host tunneli orqali internet va LAN bitta shlyuz IP'sida (runbook §0.1).
- Hisob qulfi: qulf tugagach bitta xato yana qulflaydi (kalit egasi admin'ni uzoq qulflab turishi mumkin; chiqish — CLI
  `reset-password`); «Locked» auditida kalit/kompyuter nomi yo'q.
- Admin ikkinchi Admin hisobi orqali o'z parolini joriy parolsiz almashtira oladi; parol o'rnatishda joriy parol urinishlari
  cheklanmagan.
- Login limiti kalit tekshiruvidan oldin; `ACCOUNT_LOCKED` va hash vaqti login mavjudligini bildiradi.
- Eski hash yangilanayotganda parallel admin tahriri — 500 (qayta urinish yetarli).
- Yakunlanmagan login urinishi (Verify paytida restart) chegaradan past bo'lsa hisoblagichda qoladi — keyingi muvaffaqiyatli
  kirishgacha qulf bitta xato erta tushadi.
- Hisob qulfi va kod limitlari bitta server jarayoni ichida atomik — server bitta replika bo'lishi shart (runbook boshida);
  `LockoutGate` barcha o'rnatmalar uchun bitta semafor (qisqa o'qish/yozish, PBKDF2 tashqarida).
- Parallel noto'g'ri parollarda 429 xabaridagi qolgan daqiqa taxminiy (kutilayotgan qulf muddati).
- O'rnatma GUID'ini bilgan kishi (QR, sobiq xodim telefoni) shu o'rnatmaga juftlash/JOIN'ni daqiqalab bloklay oladi; 429
  javobi o'rnatma mavjudligini bildiradi.
- Qo'lda juftlash (InstallationId'siz, faqat server + kod) IP bo'yicha cheklanadi — shlyuz ortida hamma bitta IP; QR bilan
  juftlash tavsiya (APK QR'da Id yuboradi).
- Telefon bekor qilishi 403 olsa, APK'da voqea bekor qilingan bo'lib qoladi.
- APK «Server rad etgan voqealar»ning faqat sonini ko'rsatadi (qaysilari — ro'yxat yo'q); boshqa o'rnatmaga qayta juftlangach
  eski o'rnatmaning jo'natilmagan/rad etilgan voqealari ko'rinmaydi.
- Birlashtirishdan keyin: telefon B ning eski voqealarini ko'rmaydi (faqat ko'rinish); A da qolgan voqeani bekor qilish 404;
  qaytarishdan keyin Seq telefon kursoridan past bo'lishi mumkin; A terminal ro'yxati/holati qoldiqlari B da; iz (fingerprint)
  xodim/tabel/qurilma o'zgarishini qamramaydi (haqiqiy ishga tushirish qayta tahlil qiladi).
